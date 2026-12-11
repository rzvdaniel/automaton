using Automaton.Api.Enums;
using Automaton.Api.ServerBackup;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Automaton.Api.Controllers.Admin;

[ApiController]
[Route("api/admin/installation/backup-storage")]
[Authorize(Roles = UserRole.SystemAdministrator)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AdminBackupStorageController(BackupStorageSettings settings, ServerBackupRunner runner) : ControllerBase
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
        return NoContent();
    }

    [HttpGet("results")]
    public async Task<IActionResult> Results(CancellationToken token) => Ok(await settings.GetResultsAsync(token));

    [HttpPost("run")]
    public async Task<IActionResult> Run(CancellationToken token)
        => await runner.RunAsync(DateTime.UtcNow, token)
            ? Ok(await settings.GetResultsAsync(token))
            : Conflict(new { message = "A backup is already running." });
}
