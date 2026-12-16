using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Api.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Automaton.Api.Controllers;

/// <summary>Generic application deployment endpoints.</summary>
[ApiController]
[Route("")]
public sealed class AppDeploymentController(
    AppsService appsService,
    UserContextService userContextService,
    ConfirmedEmailGuardService confirmedEmailGuardService,
    IAppDeployCapabilityService appDeployCapabilityService,
    ManagedRunnerBootstrapService managedRunnerBootstrapService,
    DeploymentOperationService deploymentOperationService,
    StoredSourceDeploymentService storedSourceDeploymentService) : ControllerBase, IAlwaysRunResultFilter
{
    /// <summary>Logs every 4xx answer, including model-binding and form-limit rejections that never reach the action body.</summary>
    [NonAction]
    public void OnResultExecuting(ResultExecutingContext context)
    {
        var status = (context.Result as Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)?.StatusCode;
        if (status is >= 400 and < 500)
        {
            var detail = context.Result is ObjectResult { Value: not null } objectResult
                ? objectResult.Value is ValidationProblemDetails validation
                    ? string.Join("; ", validation.Errors.Select(e => $"{e.Key}: {string.Join(", ", e.Value)}"))
                    : objectResult.Value.ToString()
                : "";
            Serilog.Log.Warning(
                "Deployment request rejected: Path={Path} Status={Status} ContentType={ContentType} ContentLength={ContentLength} Detail={Detail}",
                context.HttpContext.Request.Path, status, context.HttpContext.Request.ContentType,
                context.HttpContext.Request.ContentLength, detail);
        }
    }

    [NonAction]
    public void OnResultExecuted(ResultExecutedContext context)
    {
    }

    [HttpPost("api/apps/{appId:guid}/managed-runtime/readiness")]
    [Authorize(Policy = "AllowApiKey")]
    public async Task<ActionResult<ManagedRunnerBootstrapResult>> GetManagedRuntimeReadiness(
        Guid appId, CancellationToken cancellationToken) =>
        Ok(await managedRunnerBootstrapService.EnsureRunnerAssignmentAsync(
            appId, userContextService.GetUserId(), cancellationToken));

    [HttpGet("api/apps/{appId:guid}/deploy-capabilities")]
    [Authorize(Policy = "AllowApiKey")]
    public async Task<ActionResult<AppDeployCapabilitiesResponse>> GetDeployCapabilities(
        Guid appId, CancellationToken cancellationToken)
    {
        var appInfo = await appsService.GetAccessibleAppInfoByIdAsync(appId, cancellationToken);
        if (appInfo == null)
            return NotFound(new { message = "App not found" });

        var ownerId = appInfo.OwnerId ?? userContextService.GetUserId();
        return Ok(await appDeployCapabilityService.GetCapabilitiesAsync(ownerId, appId, cancellationToken));
    }

    [HttpPost("api/apps/{appId:guid}/deploy-package")]
    [Authorize(Policy = "AllowApiKey")]
    [RequestSizeLimit(AppArchiveStorageBounds.MaximumUploadBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = AppArchiveStorageBounds.MaximumUploadBytes)]
    public async Task<ActionResult<DeploymentOperationResponse>> DeployPackage(
        Guid appId, IFormFile? file, [FromQuery] bool clean = false,
        [FromQuery] string? targetSlug = null, CancellationToken cancellationToken = default)
    {
        if (!await confirmedEmailGuardService.IsConfirmedAsync(userContextService.GetUserId()))
            return StatusCode(StatusCodes.Status403Forbidden,
                new { message = ConfirmedEmailGuardService.SensitiveActionMessage });

        try
        {
            var result = await deploymentOperationService.AcceptAsync(
                appId, userContextService.GetUserId(), targetSlug, file, clean, cancellationToken);
            return AcceptedAtAction(nameof(GetDeploymentOperation),
                new { appId, operationId = result.OperationId }, result);
        }
        catch (InvalidDataException exception)
        {
            Serilog.Log.Warning("Deploy package rejected with 400: AppId={AppId} Reason={Reason}", appId, exception.Message);
            return BadRequest(new { error = exception.Message });
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Deploy package failed: AppId={AppId}", appId);
            return StatusCode(500, new { error = "Deploy package failed: " + ex.Message });
        }
    }

    [HttpPost("api/apps/{appId:guid}/deploy")]
    [Authorize(Policy = "AllowApiKey")]
    public async Task<ActionResult<DeploymentOperationResponse>> DeployStoredSource(
        Guid appId, [FromQuery] bool clean = false, [FromQuery] string? targetSlug = null,
        CancellationToken cancellationToken = default)
    {
        var userId = userContextService.GetUserId();
        if (!await confirmedEmailGuardService.IsConfirmedAsync(userId))
            return StatusCode(StatusCodes.Status403Forbidden,
                new { message = ConfirmedEmailGuardService.SensitiveActionMessage });

        try
        {
            var appInfo = await appsService.GetAccessibleAppInfoByIdAsync(appId, userId, cancellationToken);
            if (appInfo == null)
                return NotFound(new { message = "App not found" });

            var result = await storedSourceDeploymentService.AcceptAsync(
                appId, userId, appInfo.OwnerId ?? userId, targetSlug, clean, cancellationToken);
            return AcceptedAtAction(nameof(GetDeploymentOperation),
                new { appId, operationId = result.OperationId }, result);
        }
        catch (KeyNotFoundException exception)
        {
            return NotFound(new { message = exception.Message });
        }
        catch (UnauthorizedAccessException exception)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = exception.Message });
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException)
        {
            return BadRequest(new { error = exception.Message });
        }
    }

    [HttpGet("api/apps/{appId:guid}/deploy-operations/{operationId:guid}")]
    [Authorize(Policy = "AllowApiKey")]
    public async Task<ActionResult<DeploymentOperationResponse>> GetDeploymentOperation(
        Guid appId, Guid operationId, CancellationToken cancellationToken)
    {
        var result = await deploymentOperationService.GetAsync(
            appId, userContextService.GetUserId(), operationId, cancellationToken);
        return result is null ? NotFound() : Ok(result);
    }

    [HttpPost("api/apps/{appId:guid}/deploy/cancel")]
    [Authorize(Policy = "AllowApiKey")]
    public async Task<ActionResult> CancelDeployment(
        Guid appId, [FromQuery] string? targetSlug, CancellationToken cancellationToken)
    {
        try
        {
            var cancelled = await deploymentOperationService.CancelActiveAsync(
                appId, userContextService.GetUserId(), targetSlug, cancellationToken);
            return cancelled == 0 ? NotFound(new { error = "No active deployment to cancel." }) : Ok(new { cancelled });
        }
        catch (KeyNotFoundException) { return NotFound(); }
    }
}
