using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Api.Services.CompanySignIn;
using Automaton.Api.Services.Interfaces;
using Automaton.Identity.CompanySignIn;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Automaton.Api.Controllers.Admin;

[ApiController]
[Route(CompanySignInPaths.AdminRoute)]
[Authorize(Roles = UserRole.SystemAdministrator)]
public sealed class AdminCompanySignInController(
    CompanySettingsStore store, CompanyTestTicket tickets, UserContextService userContext, IAuditEventService audit,
    CompanyLinkAdministration links) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<CompanySignInState>> Get(CancellationToken token) =>
        Ok(await StateAsync(token));

    [HttpPut]
    public async Task<ActionResult<CompanySignInSettingsView>> Save([FromBody] CompanySignInSaveRequest request, CancellationToken token)
    {
        if (!CompanySettingsRules.TryParseProvider(request.Provider, out var provider))
            return BadRequest(new { error = "The provider must be Microsoft or Google." });
        if (CompanySettingsRules.Check(provider, request.TenantOrDomain, request.ClientId, request.ClientSecret) is { } problem)
            return BadRequest(new { error = problem });

        var row = await store.SaveWaitingAsync(provider, request.TenantOrDomain!, request.ClientId!, request.ClientSecret!, userContext.GetUserId(), token);
        await audit.WriteAsync("CompanySignIn.SettingsSaved", "CompanySignIn", row.Id, "Company sign-in settings saved and waiting for a test.",
            new { row.Provider, row.TenantOrDomain }, cancellationToken: token);
        return Ok(View(row, await store.PeopleToUnlinkAsync(row, token)));
    }

    [HttpPost("test")]
    public async Task<ActionResult<CompanySignInTestStart>> StartTest(CancellationToken token)
    {
        if (await store.GetWaitingAsync(token) is not { } waiting)
            return NotFound(new { error = "Save settings before testing them." });
        var ticket = tickets.Issue(new CompanyTestTicketContent(userContext.GetUserId(), waiting.Id, waiting.UpdatedAt.Ticks));
        return Ok(new CompanySignInTestStart($"{CompanySignInPaths.TestStart}?ticket={Uri.EscapeDataString(ticket)}"));
    }

    [HttpDelete]
    public async Task<IActionResult> TurnOff(CancellationToken token)
    {
        if (!await store.TurnOffAsync(token)) return NotFound();
        await audit.WriteAsync("CompanySignIn.TurnedOff", "CompanySignIn", null, "Company sign-in turned off.", cancellationToken: token);
        return NoContent();
    }

    [HttpPut("require")]
    public async Task<IActionResult> Require([FromBody] CompanySignInRequireRequest request, CancellationToken token)
    {
        if (request.Require && !await store.AnySystemAdministratorHasPasswordAsync(token))
            return BadRequest(new { error = "A system administrator with a password is needed first." });
        if (!await store.SetRequireAsync(request.Require, token))
            return NotFound(new { error = "Company sign-in is not in use yet. Test the settings first." });
        if (request.Require) await links.EndPasswordSignInsOfEveryoneButAdministratorsAsync(token);
        await audit.WriteAsync("CompanySignIn.RequireChanged", "CompanySignIn", null,
            request.Require ? "Company sign-in required for everyone." : "Company sign-in no longer required.", cancellationToken: token);
        return NoContent();
    }

    [HttpGet("users/{userId:guid}")]
    public async Task<ActionResult<CompanyLinkStatus>> UserStatus([FromRoute] Guid userId, CancellationToken token) =>
        Ok(await links.StatusAsync(userId, token));

    [HttpPut("users/{userId:guid}/password")]
    public async Task<IActionResult> AllowPassword([FromRoute] Guid userId, [FromBody] CompanyPasswordAllowedRequest request, CancellationToken token)
    {
        if (!await links.SetPasswordAllowedAsync(userId, request.Allowed, token)) return NotFound();
        await audit.WriteAsync("CompanySignIn.PasswordAllowedChanged", "CompanySignIn", userId,
            request.Allowed ? "Password sign-in allowed for one person." : "Password sign-in withdrawn for one person.", cancellationToken: token);
        return NoContent();
    }

    [HttpDelete("users/{userId:guid}/link")]
    public async Task<IActionResult> Unlink([FromRoute] Guid userId, CancellationToken token)
    {
        if (!await links.UnlinkAsync(userId, token)) return NotFound();
        await audit.WriteAsync("CompanySignIn.Unlinked", "CompanySignIn", userId, "A person was unlinked from the company account.", cancellationToken: token);
        return NoContent();
    }

    private async Task<CompanySignInState> StateAsync(CancellationToken token)
    {
        var waiting = await store.GetWaitingAsync(token);
        return new CompanySignInState(View(await store.GetWorkingAsync(token), 0), waiting is null ? null : View(waiting, await store.PeopleToUnlinkAsync(waiting, token)),
            CompanyStudioAddress.SignInRedirectUrl(Request), CompanyStudioAddress.TestRedirectUrl(Request));
    }

    private static CompanySignInSettingsView? View(CompanySignInSettings? row, int peopleToUnlink) => row is null ? null : new(
        row.Provider, row.TenantOrDomain, row.ClientId, !string.IsNullOrEmpty(row.ProtectedClientSecret), row.RequireForEveryone,
        row.UpdatedAt, row.LastTestAt, row.LastTestPassed, row.LastTestError, peopleToUnlink);
}
