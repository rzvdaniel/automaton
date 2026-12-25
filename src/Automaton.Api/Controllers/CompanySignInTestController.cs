using Automaton.Api.Services.CompanySignIn;
using Automaton.Identity.CompanySignIn;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Automaton.Api.Controllers;

[ApiController]
[AllowAnonymous]
public sealed class CompanySignInTestController(CompanySettingsStore store, CompanyTestTicket tickets) : ControllerBase
{
    [HttpGet(CompanySignInPaths.TestStart)]
    public async Task<IActionResult> Start([FromQuery] string? ticket, CancellationToken token)
    {
        var content = tickets.Read(ticket);
        var waiting = await store.GetWaitingAsync(token);
        if (content is null || waiting is null || content.SettingsId != waiting.Id || content.UpdatedAtTicks != waiting.UpdatedAt.Ticks)
            return NotFound();

        var properties = new AuthenticationProperties { RedirectUri = CompanyStudioAddress.Url(HttpContext, CompanySignInPaths.TestReturn) };
        properties.Items[CompanyTestEvents.SettingsItem] = waiting.Id.ToString("N");
        properties.Items[CompanyTestEvents.UserItem] = content.UserId.ToString("N");
        properties.Items[CompanyTestEvents.UpdatedItem] = waiting.UpdatedAt.Ticks.ToString();
        if (CompanySettingsRules.TryParseProvider(waiting.Provider, out var provider) && provider == CompanyProvider.Google)
            properties.Items["hd"] = waiting.TenantOrDomain;
        return Challenge(properties, CompanySignInPaths.TestScheme);
    }
}
