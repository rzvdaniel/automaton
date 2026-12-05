using Automaton.Api.Authentication;
using Automaton.Api.Constants;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Api.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Automaton.Api.Controllers;

public sealed record BackupAppRestoreBody(string? Backup, string? App);

/// <summary>
/// Restores one app's data from a backup still on the server, for an app that holds the approved <c>backups:restore</c>
/// permission, on behalf of a viewer who is a system administrator. The API only drops a request file; a root unit validates
/// it again, takes a safety backup and runs <c>restore.sh --app</c>.
/// </summary>
[ApiController]
[Route("api/Install/backups/restore-app")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Authorize(Policy = AppPermissionAuthenticationOptions.BackupsRestorePolicy)]
public sealed class BackupAppRestoreController(IConfiguration configuration, ViewerTokenService viewerTokens,
    ResourceAuthorizationService authorization, IAuditEventService audit) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Restore([FromBody] BackupAppRestoreBody body, CancellationToken token)
    {
        if (!Guid.TryParse(User.FindFirst("app_id")?.Value, out var appId)) return StatusCode(StatusCodes.Status403Forbidden);
        var viewer = viewerTokens.Validate(Request.Headers[ViewerHeaders.Token].FirstOrDefault(), appId);
        if (viewer is null || !await authorization.IsSystemAdministratorAsync(viewer.Value, token)) return StatusCode(StatusCodes.Status403Forbidden);

        var status = await InstallationBackups.ReadAsync(configuration, token);
        if (body.Backup is null || body.App is null || !InstallationBackups.HasAppData(status, body.Backup, body.App))
            return BadRequest(new { error = "Choose a backup that is still on the server and an app that backup holds data for." });
        if (InstallationBackups.IsRestoreRunning(configuration["Installation:BackupRequestsDirectory"] ?? InstallationBackups.DefaultRequestsDirectory, status.AppRestore))
            return Conflict(new { error = "A restore is already running." });

        await audit.WriteAsync(new AuditEventWriteRequest
        {
            EventType = AuditEventTypes.ServerBackupRequested,
            Action = AuditActions.Requested,
            EntityType = AuditEntityTypes.ServerInstallation,
            ActorUserId = viewer,
            Message = "Restoring one app's data from a backup was requested by an app for a system administrator",
            Metadata = new { AppId = appId, Permission = "backups:restore", body.Backup, RestoredApp = body.App },
            FailOnError = true
        }, token);

        return await InstallationBackups.RequestAppRestoreAsync(configuration, body.Backup, body.App, token) switch
        {
            InstallationBackupRequestResult.Accepted => Accepted(new { requested = true }),
            InstallationBackupRequestResult.InProgress => Conflict(new { error = "A restore is already running." }),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "This server cannot restore an app from an app yet. An administrator can enable it with backup.sh --install-timer on the server." })
        };
    }
}
