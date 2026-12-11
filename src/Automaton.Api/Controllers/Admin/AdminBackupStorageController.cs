using Automaton.Api.Constants;
using Automaton.Api.Enums;
using Automaton.Api.Models;
using Automaton.Api.Services.Interfaces;
using Automaton.Api.ServerBackup;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Automaton.Api.Controllers.Admin;

[ApiController]
[Route("api/admin/installation/backup-storage")]
[Authorize(Roles = UserRole.SystemAdministrator)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AdminBackupStorageController(BackupStorageSettings settings, ServerBackupRunner runner, AppRestoreRunner restorer, RestoreDrillRunner drills, IAuditEventService audit) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken token)
    {
        try { return Ok(await settings.GetSummaryAsync(token)); }
        catch (BackupStorageUnreadableException error) { return Conflict(new { message = error.Message }); }
    }

    [HttpPut]
    public async Task<IActionResult> Put(BackupStorageInput input, CancellationToken token)
    {
        try { await settings.SaveAsync(input, token); }
        catch (ArgumentException error) { return BadRequest(new { message = error.Message }); }
        catch (BackupStorageUnreadableException error) { return Conflict(new { message = error.Message }); }
        await Audit(AuditEventTypes.BackupStorageChanged, AuditActions.Changed, "Backup storage settings were changed", new { input.Endpoint, input.Bucket, input.Region, input.Keep }, token);
        return NoContent();
    }

    [HttpPut("runners/{runnerId:guid}/allowed")]
    public async Task<IActionResult> AllowRunner(Guid runnerId, [FromBody] bool allowed, CancellationToken token)
    {
        await settings.SetRunnerAllowedAsync(runnerId, allowed, token);
        await Audit(AuditEventTypes.BackupStorageChanged, AuditActions.Changed,
            allowed ? "A Runner was allowed to receive the backup storage access" : "A Runner may no longer receive the backup storage access", new { RunnerId = runnerId, Allowed = allowed }, token);
        return NoContent();
    }

    [HttpGet("results")]
    public async Task<IActionResult> Results(CancellationToken token) => Ok(await settings.GetResultsAsync(token));

    [HttpPost("run")]
    public async Task<IActionResult> Run(CancellationToken token)
    {
        await Audit(AuditEventTypes.BackupRunStarted, AuditActions.Started, "Runner backups were started by hand", null, token);
        return await runner.RunAsync(DateTime.UtcNow, token)
            ? Ok(await settings.GetResultsAsync(token))
            : Conflict(new { message = "A backup is already running." });
    }

    [HttpGet("drills")]
    public async Task<IActionResult> Drills(CancellationToken token) => Ok(await settings.GetDrillsAsync(token));

    [HttpPost("drills/run")]
    public async Task<IActionResult> RunDrills(CancellationToken token)
    {
        await Audit(AuditEventTypes.BackupRunStarted, AuditActions.Started, "Restore drills were started by hand", null, token);
        return await drills.RunAsync(DateTime.UtcNow, TimeSpan.Zero, token)
            ? Ok(await settings.GetDrillsAsync(token))
            : Conflict(new { message = "A backup or restore test is already running." });
    }

    [HttpGet("removed-runners")]
    public async Task<IActionResult> RemovedRunners(CancellationToken token) => Ok(await settings.GetRemovedRepositoriesAsync(token));

    [HttpPost("runners/{runnerId:guid}/restore-from/{fromRunnerId:guid}")]
    public async Task<IActionResult> RestoreReplacement(Guid runnerId, Guid fromRunnerId, CancellationToken token)
    {
        await Audit(AuditEventTypes.AppDataRestoreStarted, AuditActions.Started, "The apps of a replacement Runner were restored from another Runner's off-site backups",
            new { RunnerId = runnerId, FromRunnerId = fromRunnerId }, token);
        return Ok(await restorer.RestoreReplacementAsync(runnerId, fromRunnerId, token));
    }

    public sealed record RestoreAppBody(Guid? RunnerId, string? Source, Guid? FromRunnerId);

    [HttpPost("apps/{appId:guid}/restore")]
    public async Task<IActionResult> RestoreApp(Guid appId, [FromBody] RestoreAppBody body, CancellationToken token)
    {
        var source = body.Source?.ToLowerInvariant() switch { "local" or null => AppRestoreSource.Local, "storage" => AppRestoreSource.Storage, _ => (AppRestoreSource?)null };
        if (source is null) return BadRequest(new { message = "Source must be local or storage." });
        await Audit(AuditEventTypes.AppDataRestoreStarted, AuditActions.Started, "An app's data restore from a backup was started",
            new { AppId = appId, body.RunnerId, Source = source.ToString(), body.FromRunnerId }, token);
        var outcome = await restorer.RestoreAsync(appId, body.RunnerId, source.Value, body.FromRunnerId, token);
        return outcome.Accepted ? Ok(outcome.Result) : Conflict(new { message = outcome.Error });
    }

    private Task Audit(string type, string action, string message, object? metadata, CancellationToken token)
        => audit.WriteAsync(new AuditEventWriteRequest
        {
            EventType = type, Action = action, EntityType = AuditEntityTypes.ServerInstallation, Message = message, Metadata = metadata, FailOnError = true
        }, token);
}
