using System.Net;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Controllers;

/// <summary>
/// Answers store.&lt;domain&gt; (Traefik rewrites its path here): redirects to the server's public Front Keeper app when
/// one is installed, otherwise shows a short page about installing it.
/// </summary>
[ApiController]
[Route("api/public/store/front")]
[AllowAnonymous]
public class StoreRedirectController(ApplicationDbContext dbContext) : ControllerBase
{
    private const string FrontKeeperFolder = "publishing/front-keeper";

    [HttpGet]
    public async Task<IActionResult> Get()
    {
        var url = await dbContext.WebApps
            .AsNoTracking()
            .Where(a => a.InstalledFromFolder == FrontKeeperFolder
                && a.IsPublished && !a.IsPaused
                && a.RuntimeVisibility == AppRuntimeVisibilities.Public
                && a.PublicUrl != null)
            .OrderBy(a => a.Created)
            .Select(a => a.PublicUrl)
            .FirstOrDefaultAsync(HttpContext.RequestAborted);

        if (Uri.TryCreate(url, UriKind.Absolute, out var target)
            && (target.Scheme == Uri.UriSchemeHttps || target.Scheme == Uri.UriSchemeHttp))
        {
            return Redirect(target.AbsoluteUri);
        }

        var studio = WebUtility.HtmlEncode($"https://studio.{Request.Host.Host.Split('.', 2).LastOrDefault()}");
        var html = "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
            + "<title>No app store yet</title></head><body style=\"font-family:system-ui,sans-serif;max-width:36rem;margin:4rem auto;padding:0 1rem\">"
            + "<h1>No app store yet</h1><p>This server does not publish a storefront. Install <strong>Front Keeper</strong> from the catalog in "
            + $"<a href=\"{studio}\">Studio</a>, then make it public to list your published apps here.</p></body></html>";
        return Content(html, "text/html; charset=utf-8");
    }
}
