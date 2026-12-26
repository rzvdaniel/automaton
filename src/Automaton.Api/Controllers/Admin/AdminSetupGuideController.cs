using Automaton.Api.Enums;
using Automaton.Api.Home;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Automaton.Api.Controllers.Admin;

/// <summary>What is left to set up on this server. Only system administrators; the answer never holds a key or a secret.</summary>
[ApiController]
[Route("api/admin/setup-guide")]
[Authorize(Roles = UserRole.SystemAdministrator)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AdminSetupGuideController(SetupGuideService guide) : BaseController
{
    [HttpGet]
    public async Task<ActionResult<SetupGuideResponse>> Get(CancellationToken token)
        => GetUserId() is var userId && userId != Guid.Empty ? Ok(await guide.GetAsync(userId, token)) : Unauthorized();

    [HttpPut("steps/{id}/not-needed")]
    public Task<IActionResult> NotNeeded(string id, CancellationToken token) => SetNotNeeded(id, true, token);

    [HttpDelete("steps/{id}/not-needed")]
    public Task<IActionResult> Needed(string id, CancellationToken token) => SetNotNeeded(id, false, token);

    [HttpPut("hidden")]
    public async Task<IActionResult> Hide([FromBody] SetupGuideHiddenRequest request, CancellationToken token)
    {
        var userId = GetUserId();
        if (userId == Guid.Empty) return Unauthorized();
        await guide.SetHiddenAsync(userId, request.Hidden, token);
        return NoContent();
    }

    private async Task<IActionResult> SetNotNeeded(string id, bool notNeeded, CancellationToken token)
    {
        if (!SetupGuideService.IsStep(id)) return NotFound(new { message = "No such setup step." });
        if (!SetupGuideService.CanSkip(id)) return BadRequest(new { message = "This step cannot be marked as not needed." });
        await guide.SetNotNeededAsync(id, notNeeded, token);
        return NoContent();
    }
}
