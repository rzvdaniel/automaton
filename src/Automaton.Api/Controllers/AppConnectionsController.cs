using Automaton.Api.Authentication;
using Automaton.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Automaton.Api.Controllers;

public sealed record ChooseConnectionAppRequest(Guid AppId);
public sealed record DecideConnectionRequest(bool Approved, string? Fingerprint);

[ApiController]
[Route("api/apps/{appId:guid}/connections")]
public sealed class AppConnectionsController(AppConnectionService connections) : ControllerBase
{
    [HttpGet]
    [Authorize(Policy = "AllowApiKey")]
    public async Task<IActionResult> Get(Guid appId, CancellationToken token)
        => User.HasClaim(claim => claim.Type == PrivateAppAuthConstants.ScopeClaim) ? Forbid()
            : await RunAsync(appId, () => Task.CompletedTask, token);

    [HttpPut("{name}/app")]
    [Authorize(Policy = AppConnectionDecision.PolicyName)]
    public Task<IActionResult> Choose(Guid appId, string name, [FromBody] ChooseConnectionAppRequest request, CancellationToken token)
        => RunAsync(null, () => connections.ChooseAsync(appId, name, request.AppId, token), token);

    [HttpPut("{name}/decision")]
    [Authorize(Policy = AppConnectionDecision.PolicyName)]
    public Task<IActionResult> Decide(Guid appId, string name, [FromBody] DecideConnectionRequest request, CancellationToken token)
        => RunAsync(null, () => connections.DecideAsync(appId, name, request.Approved, request.Fingerprint, token), token);

    [HttpPost("{name}/token")]
    [Authorize(Policy = AppConnectionDecision.PolicyName)]
    public Task<IActionResult> RenewToken(Guid appId, string name, CancellationToken token)
        => RunAsync(null, () => connections.RenewTokenAsync(appId, name, token), token);

    [HttpDelete("{name}")]
    [Authorize(Policy = AppConnectionDecision.PolicyName)]
    public Task<IActionResult> Remove(Guid appId, string name, CancellationToken token)
        => RunAsync(null, () => connections.RemoveAsync(appId, name, token), token);

    [HttpGet("/api/app-connections/options")]
    [Authorize(Policy = AppConnectionDecision.PolicyName)]
    public async Task<IActionResult> Options([FromQuery] string app, [FromQuery] string offer, CancellationToken token)
        => Ok(await connections.OptionsAsync(app, offer, token));

    [HttpGet("/api/admin/app-connections")]
    [Authorize(Policy = PermissionsAdminKey.PolicyName)]
    public async Task<IActionResult> Waiting(CancellationToken token) => Ok(new { items = await connections.WaitingAsync(token) });

    private async Task<IActionResult> RunAsync(Guid? show, Func<Task> action, CancellationToken token)
    {
        try
        {
            await action();
            return show is { } appId ? Ok(await connections.GetAsync(appId, token)) : NoContent();
        }
        catch (KeyNotFoundException error) { return NotFound(new { message = error.Message }); }
        catch (UnauthorizedAccessException error) { return StatusCode(StatusCodes.Status403Forbidden, new { message = error.Message }); }
        catch (InvalidOperationException error) { return BadRequest(new { message = error.Message }); }
        catch (AppConnectionChangedException error) { return Conflict(new { message = error.Message }); }
    }
}
