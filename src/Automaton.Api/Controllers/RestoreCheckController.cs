using System.Globalization;
using System.Security.Claims;
using Automaton.Api.Authentication;
using Automaton.Api.Constants;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Api.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Automaton.Api.Controllers;

public sealed record RestoreCheckSettingsBody(bool Enabled, string? Schedule);

/// <summary>
/// Reports the restore check, changes its setting and schedule and asks for a run. Allowed for system administrators and for
/// an app holding the approved <c>backups:check</c> permission; <c>backups:read</c> does not reach it. The API only drops
/// request files that root units on the host validate and apply.
/// </summary>
[ApiController]
[Route("api/Install/backups/restore-check")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Authorize(Policy = AppPermissionAuthenticationOptions.BackupsCheckPolicy)]
public sealed class RestoreCheckController(IConfiguration configuration, IAuditEventService audit) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken token) => Ok(await RestoreCheck.ReadAsync(configuration, token));

    [HttpPut]
    public async Task<IActionResult> Set([FromBody] RestoreCheckSettingsBody body, CancellationToken token)
    {
        if (!RestoreCheck.IsValidSchedule(body.Schedule))
            return BadRequest(new { error = $"Choose a schedule: {string.Join(", ", RestoreCheck.Schedules)}." });
        await AuditAsync(AuditActions.Updated, "The restore check setting or schedule was changed", new { body.Enabled, body.Schedule }, token);
        return Respond(await RestoreCheck.RequestSettingsAsync(configuration, new RestoreCheckSettingsRequest(body.Enabled, body.Schedule!), token),
            "A settings change is already waiting to be applied.");
    }

    [HttpPost("run")]
    public async Task<IActionResult> Run(CancellationToken token)
    {
        await AuditAsync(AuditActions.Requested, "A restore check was requested", new { }, token);
        return Respond(await RestoreCheck.RequestRunAsync(configuration, RequestedBy(), DateTimeOffset.UtcNow, token),
            "A restore check is already requested.");
    }

    private IActionResult Respond(InstallationBackupRequestResult result, string conflict) => result switch
    {
        InstallationBackupRequestResult.Accepted => Accepted(new { requested = true }),
        InstallationBackupRequestResult.InProgress => Conflict(new { error = conflict }),
        _ => StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "This server cannot take restore check requests yet. An administrator can enable it with restore-check.sh --install-timer on the server." })
    };

    private string RequestedBy()
        => User.FindFirstValue("app_id") is { } appId
            ? $"app {appId}"
            : User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "administrator";

    private Task AuditAsync(string action, string message, object metadata, CancellationToken token)
    {
        var app = Guid.TryParse(User.FindFirstValue("app_id"), out var appId) ? appId : (Guid?)null;
        Guid? user = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) && app is null ? userId : null;
        return audit.WriteAsync(new AuditEventWriteRequest
        {
            EventType = AuditEventTypes.ServerBackupRequested,
            Action = action,
            EntityType = AuditEntityTypes.ServerInstallation,
            ActorUserId = user,
            Message = message,
            Metadata = new { AppId = app?.ToString(null, CultureInfo.InvariantCulture), Permission = "backups:check", Detail = metadata },
            FailOnError = true
        }, token);
    }
}
