using Automaton.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Automaton.Api.Controllers;

/// <summary>An app's data folder, read-only. Every refusal for someone without access is a 404.</summary>
[ApiController]
[Route("api/apps/{id:guid}/files")]
[Authorize(Policy = "AllowApiKey")]
public sealed class AppDataFilesController(AppFilesService files) : ControllerBase
{
    [HttpGet("available")]
    public Task<IActionResult> Available(Guid id, CancellationToken token)
        => Run(async () =>
        {
            await files.CheckAvailableAsync(id, token);
            return NoContent();
        });

    [HttpGet]
    public Task<IActionResult> List(Guid id, [FromQuery] string? path, [FromQuery] string? volume, CancellationToken token)
        => Run(async () => Ok(await files.ListAsync(id, volume, path, token)));

    /// <summary>The file as a download, or with <c>view=true</c> as plain text of at most 1 MB.</summary>
    [HttpGet("content")]
    public Task<IActionResult> Content(
        Guid id, [FromQuery] string? path, [FromQuery] string? volume, [FromQuery] bool view, CancellationToken token)
        => Run(async () =>
        {
            Response.Headers.XContentTypeOptions = "nosniff";
            if (view) return Content(await files.ViewAsync(id, volume, path, token), "text/plain; charset=utf-8");
            var reply = await files.DownloadAsync(id, volume, path, token);
            Response.RegisterForDispose(reply);
            var stream = await reply.Response.Content.ReadAsStreamAsync(token);
            return File(stream, "application/octet-stream", Path.GetFileName(path!));
        });

    private static async Task<IActionResult> Run(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (AppFilesException exception)
        {
            return new ObjectResult(new { message = exception.Message }) { StatusCode = exception.StatusCode };
        }
    }
}
