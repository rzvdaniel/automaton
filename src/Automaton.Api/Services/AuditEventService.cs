using Serilog;
using Serilog.Events;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Automaton.Api.Services.Interfaces;
using Automaton.Api.Constants;
using Automaton.Api.Models;
using Automaton.Api.Logging;
using Automaton.Api.Data;
using Automaton.Api.Entities;

namespace Automaton.Api.Services;

public class AuditEventService : IAuditEventService
{
    private static readonly JsonSerializerOptions MetadataJsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string[] SensitiveMetadataKeys =
    [
        "apikey",
        "rawkey",
        "key",
        "secret",
        "token",
        "password",
        "hash",
        "connectionstring",
        "authorization"
    ];
    // The event type property is named AuditEventType because EventTypeEnricher already adds a
    // numeric EventType to every API log event; reusing the name would flip its type here.
    private const string AuditLogMessageTemplate =
        "Audit {AuditEventType} {Action} {Outcome} {EntityType} {EntityId} {ActorUserId} {TargetUserId} {IpAddress} {Message} {MetadataJson}";

    private readonly ApplicationDbContext _dbContext;
    private readonly UserContextService _userContextService;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly Serilog.ILogger _logger;

    public AuditEventService(
        ApplicationDbContext dbContext,
        UserContextService userContextService,
        IHttpContextAccessor httpContextAccessor,
        Serilog.ILogger? logger = null)
    {
        _dbContext = dbContext;
        _userContextService = userContextService;
        _httpContextAccessor = httpContextAccessor;
        _logger = (logger ?? Serilog.Log.Logger).ForContext<AuditEventService>();
    }

    internal const string ViaCliKey = " (via CLI key ";

    /// <summary>Names the admin-scoped CLI key when one made the change, so the audit log never shows it as a Studio action.</summary>
    private string ViaKeySuffix()
    {
        var user = _httpContextAccessor.HttpContext?.User;
        return user?.FindFirst("api_key_scope")?.Value == nameof(Automaton.Core.Enums.ApiKeyScope.PermissionsAdmin)
            ? $"{ViaCliKey}{user.FindFirst("api_key_id")?.Value})"
            : string.Empty;
    }

    public async Task WriteAsync(
        AuditEventWriteRequest request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var actorUserId = request.ActorUserId ?? _userContextService.GetUserId();
            var ipAddress = _httpContextAccessor.HttpContext?.Connection.RemoteIpAddress?.ToString();
            var metadataJson = SanitizeMetadataJson(request.Metadata);
            var eventType = string.IsNullOrWhiteSpace(request.EventType)
                ? BuildEventType(request.Action, request.EntityType)
                : request.EventType;

            var auditEvent = new AuditEvent
            {
                Id = Guid.NewGuid(),
                Category = LogCategories.Audit,
                Action = request.Action,
                EntityType = request.EntityType,
                EntityId = request.EntityId,
                UserId = actorUserId == Guid.Empty ? null : actorUserId,
                TargetUserId = request.TargetUserId,
                UserName = _userContextService.GetUserName(),
                Outcome = request.Outcome,
                EventType = eventType,
                Message = request.Message + ViaKeySuffix(),
                MetadataJson = metadataJson,
                IpAddress = ipAddress,
                CreatedAtUtc = DateTime.UtcNow
            };

            _dbContext.AuditEvents.Add(auditEvent);
            await _dbContext.SaveChangesAsync(cancellationToken);

            // Every audit event is also written to the server logs so admins can search who did
            // what in the log files or VictoriaLogs (category:Audit). Success is Information; any
            // non-success outcome is Warning. Error stays for faults in our own code.
            var level = string.Equals(auditEvent.Outcome, AuditOutcomes.Success, StringComparison.OrdinalIgnoreCase)
                ? LogEventLevel.Information
                : LogEventLevel.Warning;
            _logger
                .ForContext("category", LogCategories.Audit)
                .Write(
                    level,
                    AuditLogMessageTemplate,
                    auditEvent.EventType,
                    auditEvent.Action,
                    auditEvent.Outcome,
                    auditEvent.EntityType,
                    auditEvent.EntityId,
                    auditEvent.UserId,
                    auditEvent.TargetUserId,
                    auditEvent.IpAddress,
                    auditEvent.Message,
                    auditEvent.MetadataJson);
        }
        catch (Exception ex)
        {
            _logger.Warning(
                ex,
                "Failed to write audit event {EntityType} {Action} {EntityId}",
                request.EntityType,
                request.Action,
                request.EntityId);

            if (request.FailOnError)
            {
                throw;
            }
        }
    }

    public async Task WriteAsync(
        string action,
        string entityType,
        Guid? entityId,
        string message,
        object? metadata = null,
        string outcome = "Success",
        bool failOnError = false,
        CancellationToken cancellationToken = default)
    {
        await WriteAsync(
            new AuditEventWriteRequest
            {
                Action = action,
                EntityType = entityType,
                EntityId = entityId,
                Message = message,
                Metadata = metadata,
                Outcome = outcome,
                FailOnError = failOnError
            },
            cancellationToken);
    }

    private static string BuildEventType(string action, string entityType)
    {
        return $"{NormalizeEventPart(entityType)}{NormalizeEventPart(action)}";
    }

    private static string NormalizeEventPart(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        var capitalizeNext = true;

        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(capitalizeNext ? char.ToUpperInvariant(ch) : ch);
                capitalizeNext = false;
            }
            else
            {
                capitalizeNext = true;
            }
        }

        return builder.ToString();
    }

    internal static string? SanitizeMetadataJson(object? metadata)
    {
        if (metadata is null)
        {
            return null;
        }

        var metadataNode = JsonSerializer.SerializeToNode(metadata, MetadataJsonOptions);
        SanitizeMetadataNode(metadataNode);
        return metadataNode?.ToJsonString(MetadataJsonOptions);
    }

    private static void SanitizeMetadataNode(JsonNode? node)
    {
        if (node is JsonObject jsonObject)
        {
            foreach (var property in jsonObject.ToList())
            {
                if (property.Key is null)
                {
                    continue;
                }

                if (IsSensitiveMetadataKey(property.Key))
                {
                    jsonObject[property.Key] = "[REDACTED]";
                    continue;
                }

                SanitizeMetadataNode(property.Value);
            }

            return;
        }

        if (node is JsonArray jsonArray)
        {
            foreach (var item in jsonArray)
            {
                SanitizeMetadataNode(item);
            }
        }
    }

    private static bool IsSensitiveMetadataKey(string key)
    {
        var normalizedKey = key.Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();

        return SensitiveMetadataKeys.Any(normalizedKey.Contains);
    }
}
