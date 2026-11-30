using Automaton.Api.Services;
using Automaton.Api.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Automaton.Api.Controllers;

public sealed record AppPermissionsResponse(
    IReadOnlyList<AppPermissionStatus> Permissions,
    IReadOnlyList<string> Waiting,
    string? ApprovalUrl,
    IReadOnlyList<string> SuspendedHostAccess);

/// <summary>
/// The permissions an app requests and their approval state, for the app's owners and their agents (API keys
/// allowed). Read-only: only a system administrator approves, in Studio, at <c>ApprovalUrl</c>.
/// </summary>
[ApiController]
[Authorize(Policy = "AllowApiKey")]
[Route("api/apps/{appId:guid}/permissions")]
public sealed class AppPermissionsController(
    AppPermissionService permissions,
    ResourceAuthorizationService authorization,
    UserContextService users,
    ConfigurationService configuration,
    Automaton.Api.ServerCleanup.HostExecService hostExec) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(Guid appId, CancellationToken token)
    {
        if (!await authorization.CanUpdateAppAsync(appId, users.GetUserId(), token)) return Forbid();
        try
        {
            var statuses = await permissions.GetStatusAsync(appId, token);
            var waiting = AppPermissionService.Waiting(statuses);
            // Machines where host access (runner:host-exec) was suspended because the app changed; it waits for an administrator too.
            IReadOnlyList<string> suspended = statuses.Any(item => item.Permission == AppPermissionApproval.RunnerHostExec)
                ? await hostExec.SuspendedMachinesAsync(appId, token) : [];
            return Ok(new AppPermissionsResponse(statuses, waiting,
                waiting.Count > 0 || suspended.Count > 0 ? AppPermissionService.ApprovalUrl(configuration.WebsiteUrl, appId) : null, suspended));
        }
        catch (KeyNotFoundException) { return NotFound(); }
    }
}
