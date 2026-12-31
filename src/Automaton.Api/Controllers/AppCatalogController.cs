using Automaton.Api.Models;
using Automaton.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Automaton.Api.Controllers;

/// <summary>The app catalog (read from the official automaton-apps repository) and installing from it or from a Git URL.</summary>
// A development API key (the scope automaton login creates) may list and install catalog apps, so the CLI and AI agents can do what Studio does; read-only, runner and web-app keys are refused.
[Authorize(Policy = "DeveloperApiAccess")]
public class CatalogController(AppCatalogService catalog, AppCatalogInstallService installer, AppCatalogUpdateService updater) : BaseController
{
    [HttpGet]
    public async Task<ActionResult<CatalogResponse>> Get([FromQuery] CatalogQuery query, [FromQuery] bool refresh = false, CancellationToken cancellationToken = default) =>
        Ok(await catalog.GetAsync(GetUserId(), refresh, cancellationToken, query));

    /// <summary>A private repository's read token travels in a header, never in the address, so it stays out of access logs.</summary>
    private string? TokenHeader() => Request.Headers["X-Git-Access-Token"].FirstOrDefault() is { Length: > 0 } value ? value.Trim() : null;

    [HttpGet("resolve")]
    public async Task<ActionResult<GitAppSource>> Resolve([FromQuery] string url, [FromQuery] string? tokenSecret, CancellationToken cancellationToken)
    {
        try { return Ok(await installer.ResolveUrlAsync(url, cancellationToken, TokenHeader() ?? await installer.PersonalTokenAsync(tokenSecret, cancellationToken))); }
        catch (GitRepositoryNotFoundException exception) { return NotFound(new { message = exception.Message }); }
        catch (ArgumentException exception) { return BadRequest(new { message = exception.Message }); }
    }

    [HttpGet("install-source")]
    public async Task<ActionResult<CatalogInstallSourceModel>> InstallSource(
        [FromQuery] string repo, [FromQuery] string commit, [FromQuery] string? folder, [FromQuery] string? tokenSecret, CancellationToken cancellationToken, [FromQuery] Guid? appId = null)
    {
        try
        {
            var source = AppCatalogInstallService.Validate(repo, folder, commit);
            var token = TokenHeader() ?? await installer.PersonalTokenAsync(tokenSecret, cancellationToken);
            if (token is null && appId is { } app) token = await updater.TokenForOwnRepositoryAsync(app, source, cancellationToken);
            return Ok(await installer.GetSourceAsync(source, cancellationToken, token));
        }
        catch (ArgumentException exception) { return BadRequest(new { message = exception.Message }); }
    }

    [HttpPost("install")]
    public async Task<ActionResult<AppModel>> Install([FromBody] CatalogInstallRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var app = await installer.InstallAsync(request, cancellationToken);
            return Created($"/api/apps/{app.Id}", app);
        }
        catch (ArgumentException exception) { return BadRequest(new { message = exception.Message }); }
    }

    /// <summary>Whether the catalog pins a newer commit than the one this app was installed from, and what would change.</summary>
    [HttpGet("apps/{appId:guid}/update")]
    public async Task<ActionResult<AppCatalogUpdateModel>> GetUpdate(Guid appId, [FromQuery] bool refresh = false, CancellationToken cancellationToken = default)
    {
        try { return Ok(await updater.GetAsync(appId, cancellationToken, refresh)); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (ArgumentException exception) { return BadRequest(new { message = exception.Message }); }
    }

    /// <summary>Replaces the app's files with the catalog's newer commit and redeploys it; data, settings, secrets and schedules stay.</summary>
    [HttpPost("apps/{appId:guid}/update")]
    public async Task<ActionResult<DeploymentOperationResponse>> Update(Guid appId, [FromBody] AppCatalogUpdateRequest request, CancellationToken cancellationToken)
    {
        try { return Accepted(await updater.UpdateAsync(appId, request ?? new AppCatalogUpdateRequest(), cancellationToken)); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (Exception exception) when (exception is HttpRequestException || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        { return StatusCode(StatusCodes.Status502BadGateway, new { message = "GitHub could not be reached. Nothing was changed. Try again." }); }
        catch (UnauthorizedAccessException exception) { return StatusCode(StatusCodes.Status403Forbidden, new { message = exception.Message }); }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or InvalidDataException)
        { return BadRequest(new { message = exception.Message }); }
    }

    /// <summary>Makes an uploaded app get its files and updates from a Git repository; the app, its data, settings and secrets stay.</summary>
    [HttpPost("apps/{appId:guid}/connect")]
    public async Task<ActionResult<DeploymentOperationResponse>> Connect(Guid appId, [FromBody] AppGitConnectRequest request, CancellationToken cancellationToken)
    {
        try { return Accepted(await updater.ConnectAsync(appId, request, cancellationToken)); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (HttpRequestException) { return StatusCode(StatusCodes.Status502BadGateway, new { message = "GitHub could not be reached. Nothing was changed. Try again." }); }
        catch (UnauthorizedAccessException exception) { return StatusCode(StatusCodes.Status403Forbidden, new { message = exception.Message }); }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or InvalidDataException)
        { return BadRequest(new { message = exception.Message }); }
    }

    /// <summary>Keeps the owner's version (no update is offered) or resumes catalog updates.</summary>
    [HttpPost("apps/{appId:guid}/update/pause")]
    public async Task<IActionResult> PauseUpdates(Guid appId, [FromBody] AppCatalogPauseRequest request, CancellationToken cancellationToken)
    {
        try { await updater.SetPausedAsync(appId, request.Paused, cancellationToken); return NoContent(); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (UnauthorizedAccessException exception) { return StatusCode(StatusCodes.Status403Forbidden, new { message = exception.Message }); }
    }
}
