using Automaton.Api.Services;
using Automaton.Core.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Automaton.Api.Controllers;

public sealed record SetAppSecretRequest(string Value, string? Description = null);

public sealed record AppSecretStatusRequest(List<ApplicationSecretDeclaration> Secrets);

/// <summary>
/// Write-only secrets, addressed relative to an app: its own (<c>scope=app</c>, the default), its project's
/// vault (<c>scope=project</c>) or the caller's vault (<c>scope=user</c>). Names and versions are listed;
/// values are never returned.
/// </summary>
[ApiController]
[Authorize(Policy = "AllowApiKey")]
[Route("api/apps/{appId:guid}/secrets")]
public sealed class AppSecretsController(AppSecretService secrets, UserContextService users) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(Guid appId, [FromQuery] string scope = AppSecretScopes.App, CancellationToken token = default)
        => await Run(async () => Ok(await secrets.ListAsync(appId, users.GetUserId(), scope, token)));

    [HttpPut("{name}")]
    public async Task<IActionResult> Set(Guid appId, string name, [FromBody] SetAppSecretRequest request,
        [FromQuery] string scope = AppSecretScopes.App, CancellationToken token = default)
        => await Run(async () => Ok(await secrets.SetAsync(appId, users.GetUserId(), scope, name, request.Value, request.Description, token)));

    [HttpDelete("{name}")]
    public async Task<IActionResult> Delete(Guid appId, string name, [FromQuery] string scope = AppSecretScopes.App,
        CancellationToken token = default)
        => await Run(async () => await secrets.DeleteAsync(appId, users.GetUserId(), scope, name, token) ? NoContent() : NotFound());

    /// <summary>Audit history of the vault: changes and, for the app scope, deliveries. Names and versions only.</summary>
    [HttpGet("history")]
    public async Task<IActionResult> History(Guid appId, [FromQuery] string scope = AppSecretScopes.App, CancellationToken token = default)
        => await Run(async () => Ok(await secrets.HistoryAsync(appId, users.GetUserId(), scope, token)));

    /// <summary>Whether each declared secret is available to the app, and from which scope.</summary>
    [HttpPost("status")]
    public async Task<IActionResult> Status(Guid appId, [FromBody] AppSecretStatusRequest request, CancellationToken token)
        => await Run(async () => Ok(await secrets.StatusAsync(appId, users.GetUserId(), request.Secrets ?? [], token)));

    private async Task<IActionResult> Run(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (ArgumentException exception) { return BadRequest(new { message = exception.Message }); }
    }
}

/// <summary>The caller's personal vault, without an app: for example the read-only token an AI uses to install from a private repository. Values are write-only.</summary>
[ApiController]
[Authorize(Policy = "AllowApiKey")]
[Route("api/user/secrets")]
public sealed class PersonalSecretsController(AppSecretService secrets, UserContextService users) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken token) => Ok(await secrets.ListPersonalAsync(users.GetUserId(), token));

    [HttpPut("{name}")]
    public async Task<IActionResult> Set(string name, [FromBody] SetAppSecretRequest request, CancellationToken token)
    {
        try { return Ok(await secrets.SetPersonalAsync(users.GetUserId(), name, request.Value, request.Description, token)); }
        catch (ArgumentException exception) { return BadRequest(new { message = exception.Message }); }
    }

    [HttpDelete("{name}")]
    public async Task<IActionResult> Delete(string name, CancellationToken token)
        => await secrets.DeletePersonalAsync(users.GetUserId(), name, token) ? NoContent() : NotFound();
}
