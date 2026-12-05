using Automaton.Api.Authentication;
using Automaton.Api.Constants;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Api.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Automaton.Api.Controllers;

public sealed record BackupSettingsBody(int Keep, string? Time);

/// <summary>
/// Sets how many backups the server keeps and when the nightly backup runs, for an app that holds the approved
/// <c>backups:run</c> permission, on behalf of a viewer who is a system administrator. The API only drops a request
/// file; a root unit on the host validates and applies it.
/// </summary>
[ApiController]
[Route("api/Install/backups/settings")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Authorize(Policy = AppPermissionAuthenticationOptions.BackupsRunPolicy)]
public sealed class BackupSettingsController(IConfiguration configuration, ViewerTokenService viewerTokens,
    ResourceAuthorizationService authorization, IAuditEventService audit) : ControllerBase
{
    [HttpPut]
    public async Task<IActionResult> Set([FromBody] BackupSettingsBody body, CancellationToken token)
    {
        if (!Guid.TryParse(User.FindFirst("app_id")?.Value, out var appId)) return StatusCode(StatusCodes.Status403Forbidden);
        var viewer = viewerTokens.Validate(Request.Headers[ViewerHeaders.Token].FirstOrDefault(), appId);
        if (viewer is null || !await authorization.IsSystemAdministratorAsync(viewer.Value, token)) return StatusCode(StatusCodes.Status403Forbidden);
        if (!InstallationBackups.IsValidSettings(body.Keep, body.Time))
            return BadRequest(new { error = $"Keep between {InstallationBackups.MinimumKeep} and {InstallationBackups.MaximumKeep} backups and give the nightly time as HH:mm (UTC)." });

        await audit.WriteAsync(new AuditEventWriteRequest
        {
            EventType = AuditEventTypes.ServerBackupRequested,
            Action = AuditActions.Updated,
            EntityType = AuditEntityTypes.ServerInstallation,
            ActorUserId = viewer,
            Message = "Backup settings were changed by an app for a system administrator",
            Metadata = new { AppId = appId, Permission = "backups:run", body.Keep, body.Time },
            FailOnError = true
        }, token);

        return await InstallationBackups.RequestSettingsAsync(configuration, new BackupSettingsRequest(body.Keep, body.Time!), token) switch
        {
            InstallationBackupRequestResult.Accepted => Accepted(new { requested = true }),
            InstallationBackupRequestResult.InProgress => Conflict(new { error = "A settings change is already waiting to be applied." }),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "This server cannot change backup settings from an app yet. An administrator can enable it with backup.sh --install-timer on the server." })
        };
    }
}
