using System.Net.Http.Json;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services;

public sealed record BackupWebhookSummary(bool WebhookSet, bool CheckInSet);

public sealed class BackupWebhookUrlException(string message) : Exception(message);

/// <summary>The webhook and check-in addresses are secrets (they often carry a token), so they are stored encrypted and never read back.</summary>
public sealed class BackupWebhookService(ApplicationDbContext db, IDataProtectionProvider protection, IHttpClientFactory clients, ILogger<BackupWebhookService> logger)
{
    public const string ClientName = "backup-webhook";
    private const string WebhookKey = "BackupAlerts.Webhook", CheckInKey = "BackupAlerts.CheckIn";
    private readonly IDataProtector protector = protection.CreateProtector("Automaton.Backup.Alerts", "v1");

    public async Task<BackupWebhookSummary> GetSummaryAsync(CancellationToken token)
        => new(await ReadAsync(WebhookKey, token) is not null, await ReadAsync(CheckInKey, token) is not null);

    /// <summary>Null keeps the saved address; an empty string removes it.</summary>
    public async Task SaveAsync(string? webhook, string? checkIn, CancellationToken token)
    {
        await ApplyAsync(WebhookKey, webhook, "Encrypted backup alert webhook address.", token);
        await ApplyAsync(CheckInKey, checkIn, "Encrypted backup check-in address.", token);
        await db.SaveChangesAsync(token);
    }

    /// <summary>Null when no webhook is set.</summary>
    public async Task<bool?> PostAsync(string eventName, string text, CancellationToken token)
    {
        var url = await ReadAsync(WebhookKey, token);
        if (url is null) return null;
        return await SendAsync(HttpMethod.Post, url, JsonContent.Create(new { @event = eventName, text, content = text }), token);
    }

    /// <summary>Null when no check-in address is set.</summary>
    public async Task<bool?> CheckInAsync(CancellationToken token)
    {
        var url = await ReadAsync(CheckInKey, token);
        return url is null ? null : await SendAsync(HttpMethod.Get, url, null, token);
    }

    private async Task<bool> SendAsync(HttpMethod method, string url, HttpContent? content, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(method, url) { Content = content };
            using var response = await clients.CreateClient(ClientName).SendAsync(request, token);
            if (response.IsSuccessStatusCode) return true;
            logger.LogWarning("The backup alert address answered {Status}", (int)response.StatusCode);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogWarning("The backup alert address could not be reached: {Reason}", error.GetType().Name);
        }
        return false;
    }

    private async Task ApplyAsync(string key, string? value, string description, CancellationToken token)
    {
        if (value is null) return;
        var row = await db.Settings.SingleOrDefaultAsync(item => item.Key == key, token);
        if (value.Trim().Length == 0)
        {
            if (row is not null) db.Settings.Remove(row);
            return;
        }
        var address = value.Trim();
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new BackupWebhookUrlException("Enter a full address that starts with http:// or https://.");
        var protectedValue = protector.Protect(address);
        if (row is null) db.Settings.Add(new Setting { Key = key, Value = protectedValue, Description = description });
        else { row.Value = protectedValue; row.UpdatedAt = DateTime.UtcNow; }
    }

    private async Task<string?> ReadAsync(string key, CancellationToken token)
    {
        var row = await db.Settings.AsNoTracking().SingleOrDefaultAsync(item => item.Key == key, token);
        return row is null ? null : protector.Unprotect(row.Value);
    }
}
