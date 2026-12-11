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
public sealed class AdminBackupStorageController(BackupStorageSettings settings, ServerBackupRunner runner, IAuditEventService audit) : ControllerBase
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

    private Task Audit(string type, string action, string message, object? metadata, CancellationToken token)
        => audit.WriteAsync(new AuditEventWriteRequest
        {
            EventType = type, Action = action, EntityType = AuditEntityTypes.ServerInstallation, Message = message, Metadata = metadata, FailOnError = true
        }, token);
}
