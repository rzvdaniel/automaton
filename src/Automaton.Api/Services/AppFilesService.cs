using System.Net;
using System.Net.Http.Json;
using Automaton.Api.Constants;
using Automaton.Api.Data;
using Automaton.Api.Models;
using Automaton.Api.Services.Interfaces;
using Automaton.Core.Enums;
using Automaton.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services;

public sealed record AppFileEntryDto(string Name, string Kind, long? Size, DateTimeOffset? Modified);

public sealed record AppFileListingDto(
    string Volume, IReadOnlyList<string> Volumes, string Path, long? TotalBytes, IReadOnlyList<AppFileEntryDto> Entries);

public sealed record AppFileTextDto(string Text);

/// <summary>Thrown for every refusal a caller may see as a plain status code: 404 (no access, no such path), 413, 415, 503.</summary>
public sealed class AppFilesException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// Read-only view of an app's data volume, relayed to the Runner that hosts it. Owners and managers of the app may look;
/// another administrator may only while an app they manage holds an active data grant on the volume (#1704). Everyone else
/// gets 404, as if the app were not there. A look by anyone but an owner is written to Activity and the audit log (path only).
/// </summary>
public sealed class AppFilesService(
    ApplicationDbContext db,
    ResourceAuthorizationService authorization,
    UserContextService user,
    IAppVolumeRelay relay,
    RecentActivityService activity,
    IAuditEventService audit)
{
    public const int ViewLimitBytes = 1024 * 1024;

    public static bool IsSafePath(string? path) => path is null or "" || (path.Length <= 1024 && !path.StartsWith('/')
        && !path.Contains('\\') && !path.Any(char.IsControl) && !path.Split('/').Any(segment => segment == ".."));

    /// <summary>For Studio to decide whether to show the Files tab; throws the 404 when the caller may not look.</summary>
    public Task CheckAvailableAsync(Guid appId, CancellationToken token) => ResolveAsync(appId, null, null, token);

    public async Task<AppFileListingDto> ListAsync(Guid appId, string? volume, string? path, CancellationToken token)
    {
        var access = await ResolveAsync(appId, volume, path, token);
        using var reply = await SendAsync(access, "list", access.Path, null, token);
        var listing = await reply.Response.Content.ReadFromJsonAsync<RunnerListing>(token)
            ?? throw new AppFilesException(StatusCodes.Status503ServiceUnavailable, "The Runner sent no listing.");
        await RecordAsync(access, "listed", token);
        return new(access.Volume, access.Volumes, access.Path, listing.TotalBytes,
            listing.Entries.Select(e => new AppFileEntryDto(e.Name, e.Kind, e.Size, e.Modified)).ToList());
    }

    /// <summary>The file as text for the page; refused above 1 MB or when it is not text.</summary>
    public async Task<string> ViewAsync(Guid appId, string? volume, string? path, CancellationToken token)
    {
        var access = await ResolveAsync(appId, volume, path, token, requireFile: true);
        using var reply = await SendAsync(access, "content", access.Path, ViewLimitBytes + 1, token);
        await using var stream = await reply.Response.Content.ReadAsStreamAsync(token);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, token);
        if (buffer.Length > ViewLimitBytes) throw new AppFilesException(StatusCodes.Status413PayloadTooLarge, "The file is larger than 1 MB. Download it instead.");
        var bytes = buffer.ToArray();
        if (Array.IndexOf(bytes, (byte)0) >= 0) throw new AppFilesException(StatusCodes.Status415UnsupportedMediaType, "The file is not text. Download it instead.");
        await RecordAsync(access, "viewed", token);
        return new System.Text.UTF8Encoding(false, false).GetString(bytes);
    }

    /// <summary>The Runner's response for a download; the caller streams it and disposes it.</summary>
    public async Task<RunnerReply> DownloadAsync(Guid appId, string? volume, string? path, CancellationToken token)
    {
        var access = await ResolveAsync(appId, volume, path, token, requireFile: true);
        var reply = await SendAsync(access, "content", access.Path, null, token);
        await RecordAsync(access, "downloaded", token);
        return reply;
    }

    private async Task<Access> ResolveAsync(Guid appId, string? requestedVolume, string? path, CancellationToken token, bool requireFile = false)
    {
        if (!IsSafePath(path) || requireFile && string.IsNullOrEmpty(path))
            throw new AppFilesException(StatusCodes.Status400BadRequest, "The path must be relative and stay inside the data folder.");
        var userId = user.GetUserId();
        var app = await db.WebApps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == appId && a.DeletionClaimId == null, token)
            ?? throw NotFound();
        var volumes = DeclaredVolumes(app);
        var volume = requestedVolume ?? volumes.FirstOrDefault();
        if (volume is null || !volumes.Contains(volume, StringComparer.Ordinal)) throw NotFound();
        var isOwner = await authorization.CanUpdateAppAsync(appId, userId, token);
        if (!isOwner && !await HasGrantAsync(appId, volume, userId, token)) throw NotFound();
        var (targetId, runnerId) = await HostingTargetAsync(appId, token);
        return new(app, targetId, runnerId, volume, volumes, path ?? "", isOwner);
    }

    private async Task<(Guid TargetId, Guid RunnerId)> HostingTargetAsync(Guid appId, CancellationToken token)
    {
        var target = await db.AppDeploymentTargets.AsNoTracking()
            .Where(t => t.WebAppId == appId && t.IsDefault && t.GenericRuntimeDeployed && t.ExecutionRunnerId != null)
            .Select(t => new { t.Id, RunnerId = t.ExecutionRunnerId!.Value }).FirstOrDefaultAsync(token)
            ?? throw NotFound();
        return (target.Id, target.RunnerId);
    }

    private async Task<bool> HasGrantAsync(Guid appId, string volume, Guid userId, CancellationToken token)
    {
        if (!await authorization.IsAdministratorAsync(userId, token)) return false;
        var granteeIds = await db.AppDataGrants.AsNoTracking()
            .Where(g => g.SourceAppId == appId && g.Volume == volume).Select(g => g.GranteeAppId).ToListAsync(token);
        foreach (var granteeId in granteeIds)
            if (await authorization.CanUpdateAppAsync(granteeId, userId, token)) return true;
        return false;
    }

    private async Task<RunnerReply> SendAsync(Access access, string operation, string path, long? max, CancellationToken token)
    {
        var reply = await relay.SendAsync(access.RunnerId, access.App.Id, access.TargetId, access.Volume, operation, path, max, token);
        if (reply.Response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
        {
            reply.Dispose();
            throw NotFound();
        }
        if (reply.Response.IsSuccessStatusCode) return reply;
        reply.Dispose();
        throw new AppFilesException(StatusCodes.Status503ServiceUnavailable, "The Runner could not read the data folder.");
    }

    private async Task RecordAsync(Access access, string verb, CancellationToken token)
    {
        if (access.IsOwner) return;
        var actor = user.GetUserId();
        await activity.LogAppActivityAsync(ActivityType.AppFilesAccessed, access.App.Name, access.App.Id, token);
        await audit.WriteAsync(new AuditEventWriteRequest
        {
            Action = AuditActions.Viewed,
            EntityType = AuditEntityTypes.App,
            EntityId = access.App.Id,
            EventType = AuditEventTypes.AppFilesAccessed,
            Message = $"{verb} '{(access.Path.Length == 0 ? "/" : access.Path)}' in volume '{access.Volume}' of '{access.App.Name}'",
            Outcome = AuditOutcomes.Success,
            ActorUserId = actor,
            Metadata = new { access.Volume, access.Path, Operation = verb }
        });
    }

    private static AppFilesException NotFound() => new(StatusCodes.Status404NotFound, "Not found");

    private static IReadOnlyList<string> DeclaredVolumes(Entities.WebApp app)
    {
        try { return ApplicationContractSerialization.Deserialize(app.ApplicationContractJson).Compose?.Volumes ?? []; }
        catch (Exception) { return []; }
    }

    private sealed record Access(
        Entities.WebApp App, Guid TargetId, Guid RunnerId, string Volume, IReadOnlyList<string> Volumes, string Path, bool IsOwner);

    private sealed record RunnerListing(long? TotalBytes, List<RunnerEntry> Entries);

    private sealed record RunnerEntry(string Name, string Kind, long? Size, DateTimeOffset? Modified);
}

/// <summary>A Runner's answer plus the tunnel lease it holds; dispose it when the body has been read.</summary>
public sealed class RunnerReply(HttpResponseMessage response, TunnelLease lease) : IDisposable
{
    public HttpResponseMessage Response { get; } = response;

    public void Dispose()
    {
        Response.Dispose();
        lease.Dispose();
    }
}

/// <summary>Asks the Runner that hosts an app to list or read one file of one of its data volumes.</summary>
public interface IAppVolumeRelay
{
    Task<RunnerReply> SendAsync(
        Guid runnerId, Guid appId, Guid targetId, string volume, string operation, string path, long? max, CancellationToken token);
}

public sealed class TunnelAppVolumeRelay(RunnerTunnelRegistry tunnels) : IAppVolumeRelay
{
    public async Task<RunnerReply> SendAsync(
        Guid runnerId, Guid appId, Guid targetId, string volume, string operation, string path, long? max, CancellationToken token)
    {
        var lease = tunnels.TryAcquire(runnerId)
            ?? throw new AppFilesException(StatusCodes.Status503ServiceUnavailable, "The Runner that hosts this app is not connected.");
        try
        {
            var query = $"?path={Uri.EscapeDataString(path)}" + (max is { } limit ? $"&max={limit}" : "");
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(RuntimeTunnelRequestSender.TunnelBaseAddress + operation + query))
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            request.Headers.TryAddWithoutValidation(TunnelHeaders.Destination, TunnelDestinations.AppFiles);
            request.Headers.TryAddWithoutValidation(TunnelHeaders.AppId, appId.ToString("D"));
            request.Headers.TryAddWithoutValidation(TunnelHeaders.TargetId, targetId.ToString("D"));
            request.Headers.TryAddWithoutValidation(TunnelHeaders.Volume, volume);
            return new RunnerReply(await lease.Invoker.SendAsync(request, token), lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }
}
