using System.Net;
using Automaton.Api.Config;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Automaton.Api.Controllers;

/// <summary>
/// Answers store.&lt;domain&gt; (Traefik rewrites its path here): redirects to the server's public Front Keeper app when
/// one is installed, otherwise shows a short page about installing it.
/// </summary>
[ApiController]
[Route("api/public/store/front")]
[AllowAnonymous]
public class StoreRedirectController(ApplicationDbContext dbContext, IOptions<PublishedAppsConfig> publishedApps) : ControllerBase
{
    private const string FrontKeeperFolder = "publishing/front-keeper";

    [HttpGet]
    public async Task<IActionResult> Get()
    {
        var config = publishedApps.Value;
        // Only the official catalog's Front Keeper counts, and the target is built from its slug on this server's own
        // apps host; the stored address is never followed, so no app owner can send visitors elsewhere.
        var slugs = await dbContext.WebApps
            .AsNoTracking()
            .Where(a => a.InstalledFromRepo == CatalogSourceStore.OfficialRepo && a.InstalledFromFolder == FrontKeeperFolder
                && a.IsPublished && !a.IsPaused
                && a.RuntimeVisibility == AppRuntimeVisibilities.Public
                && a.PublicUrl != null)
            .OrderBy(a => a.Created)
            .Select(a => a.PublicUrl!)
            .Take(20)
            .ToListAsync(HttpContext.RequestAborted);
        var slug = slugs.FirstOrDefault(PublishedAppHostNames.IsValidPublishedSlug);

        if (slug != null && Uri.TryCreate(config.PublicBaseUrl, UriKind.Absolute, out var baseUri))
        {
            var target = new UriBuilder(baseUri) { Host = PublishedAppHostNames.BuildPublishedAppHost(slug, config.PublicBaseUrlHost), Path = "/" };
            return Redirect(target.Uri.AbsoluteUri);
        }

        var appsHost = config.PublicBaseUrlHost;
        var studio = appsHost.StartsWith("apps.", StringComparison.OrdinalIgnoreCase)
            ? $"<a href=\"{WebUtility.HtmlEncode($"https://studio.{appsHost[5..]}")}\">Studio</a>"
            : "Studio";
        var html = "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
            + "<title>No app store yet</title></head><body style=\"font-family:system-ui,sans-serif;max-width:36rem;margin:4rem auto;padding:0 1rem\">"
            + "<h1>No app store yet</h1><p>This server does not publish a storefront. Install <strong>Front Keeper</strong> from the catalog in "
            + $"{studio}, then make it public to list your published apps here.</p></body></html>";
        return Content(html, "text/html; charset=utf-8");
    }
}
