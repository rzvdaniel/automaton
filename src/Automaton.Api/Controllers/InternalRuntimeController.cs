using Automaton.Api.Authentication;
using Automaton.Api.Config;
using Automaton.Api.Data;
using Automaton.Api.Enums;
using Automaton.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Caching.Memory;
using System.Security.Cryptography;
using System.Text;

namespace Automaton.Api.Controllers;

[ApiController]
[AllowAnonymous]
[Route("/internal/runtime")]
public class InternalRuntimeController : ControllerBase
{
    private readonly ApplicationDbContext dbContext;
    private readonly ResourceAuthorizationService authorizationService;
    private readonly RuntimeCookieService runtimeCookieService;
    private readonly ViewerTokenService viewerTokens;
    private readonly ILogger<InternalRuntimeController> logger;
    private readonly PublishedAppsConfig publishedAppsConfig;
    private readonly ConfigurationService configurationService;
    private readonly IMemoryCache cache;
    private readonly ActiveApiService? activeApi;

    // Every request of a private app asks for this check; a visitor loading a page fires dozens. The answer is reused
    // briefly, so a removed share or a paused app is honoured within this time at most.
    internal static readonly TimeSpan AuthCacheLifetime = TimeSpan.FromSeconds(10);

    public InternalRuntimeController(
        ApplicationDbContext dbContext,
        ResourceAuthorizationService authorizationService,
        RuntimeCookieService runtimeCookieService,
        ViewerTokenService viewerTokens,
        ILogger<InternalRuntimeController> logger,
        IOptions<PublishedAppsConfig> publishedAppsConfig,
        ConfigurationService configurationService,
        IMemoryCache cache,
        ActiveApiService? activeApi = null)
    {
        this.cache = cache;
        this.activeApi = activeApi;
        this.configurationService = configurationService;
        this.dbContext = dbContext;
        this.authorizationService = authorizationService;
        this.runtimeCookieService = runtimeCookieService;
        this.viewerTokens = viewerTokens;
        this.logger = logger;
        this.publishedAppsConfig = publishedAppsConfig.Value;
    }

    [HttpGet("auth")]
    public async Task<IActionResult> AuthorizeRuntimeRequest(
        [FromHeader(Name = RuntimeCookieConstants.AppIdHeader)] string?[]? appIdHeaders,
        [FromHeader(Name = RuntimeCookieConstants.ProxyAuthHeader)] string?[]? proxyAuthHeaders,
        CancellationToken cancellationToken)
    {
        if (!IsAuthorizedProxyRequest(proxyAuthHeaders?.FirstOrDefault()))
        {
            logger.LogWarning("Rejected runtime auth request without valid proxy auth header.");
            return Unauthorized();
        }

        if (!Guid.TryParse(appIdHeaders?.FirstOrDefault(), out var appId))
        {
            logger.LogDebug("Runtime auth failed: missing or invalid app id header.");
            return Unauthorized();
        }

        var cookie = Request.Cookies[RuntimeCookieConstants.GetCookieName(appId)];
        if (string.IsNullOrWhiteSpace(cookie))
        {
            logger.LogDebug("Runtime auth failed for app {AppId}: missing cookie.", appId);
            return SignInRequired(appId);
        }

        var validation = runtimeCookieService.ValidateRuntimeCookie(cookie, appId);
        if (!validation.IsValid)
        {
            logger.LogDebug("Runtime auth failed for app {AppId}: invalid cookie.", appId);
            return SignInRequired(appId);
        }
        if (validation.IsRenewalDue && IsPageLoad() && IsPlainNavigation()) return SignInRequired(appId);

        var (denied, isAdministrator) = await CheckAccessAsync(appId, cookie, validation, cancellationToken);
        if (denied is not null) return denied;

        // Tell the app who is using it: the role (the app hides controls) and a short-lived token (the API's proof, for
        // changes only a system administrator may make). Traefik copies these over whatever the browser sent.
        Response.Headers[ViewerHeaders.Role] = isAdministrator ? "administrator" : "user";
        Response.Headers[ViewerHeaders.Token] = viewerTokens.Create(appId, validation.UserId);
        return NoContent();
    }

    private async Task<(IActionResult? Denied, bool IsAdministrator)> CheckAccessAsync(
        Guid appId, string cookie, RuntimeCookieValidationResult validation, CancellationToken cancellationToken)
    {
        // Another API could change access without this one noticing, so answers are not kept while one may take over.
        var keepAnswer = activeApi?.MayKeepAnswers ?? true;
        // Keyed by the cookie's hash, so one visitor's answer is never another's; only a full success is kept.
        var cacheKey = $"runtime-auth:{RuntimeAccessVersion.Current}:{appId:N}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cookie)))}";
        if (keepAnswer && cache.TryGetValue(cacheKey, out bool isAdministrator)) return (null, isAdministrator);
        if (await DenyAsync(appId, validation, cancellationToken) is { } denied) return (denied, false);
        isAdministrator = await authorizationService.IsSystemAdministratorAsync(validation.UserId, cancellationToken);
        if (keepAnswer) cache.Set(cacheKey, isAdministrator, AuthCacheLifetime);
        return (null, isAdministrator);
    }

    /// <summary>Null when the cookie's person may use the app now: still signed in to Studio, the app available and shared with them.</summary>
    private async Task<IActionResult?> DenyAsync(Guid appId, RuntimeCookieValidationResult validation, CancellationToken cancellationToken)
    {
        if (validation.SessionId is { } sessionId && !await StudioSession.IsAliveAsync(dbContext, sessionId, validation.UserId, cancellationToken))
        {
            logger.LogDebug("Runtime auth failed for app {AppId}: the Studio sign-in ended.", appId);
            return SignInRequired(appId);
        }

        var appExists = await dbContext.WebApps
            .AnyAsync(a => a.Id == appId && a.AccessStatus == AppAccessStatuses.Active
                && a.DeletionClaimId == null, cancellationToken);
        if (!appExists)
        {
            logger.LogDebug("Runtime auth failed for app {AppId}: app unavailable.", appId);
            return Unauthorized();
        }

        if (!await authorizationService.CanUseAppRuntimeAsync(appId, validation.UserId, cancellationToken))
        {
            logger.LogDebug("Runtime auth forbidden for app {AppId} and user {UserId}.", appId, validation.UserId);
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        return null;
    }

    /// <summary>A browser opening a page goes to Studio to sign in and come back; anything else gets 401.</summary>
    private IActionResult SignInRequired(Guid appId)
    {
        var uri = Request.Headers["X-Forwarded-Uri"].ToString();
        if (!IsPageLoad()) return Unauthorized();

        var returnTo = uri.StartsWith('/') && !uri.StartsWith("//", StringComparison.Ordinal)
            && !uri.Any(character => character == '\\' || char.IsControl(character)) ? uri : "/";
        var studio = configurationService.WebsiteUrl.TrimEnd('/');
        return Redirect($"{studio}/apps/{appId}/launch?to={Uri.EscapeDataString(returnTo)}");
    }

    // Traefik's own hop to the API strips X-Forwarded-Method/Uri on installations where the API is reached through
    // the proxy again, so an absent method counts as GET and an absent URI sends the visitor to the app's start page.
    private bool IsPageLoad()
    {
        var method = Request.Headers["X-Forwarded-Method"].ToString();
        return (method.Length == 0 || string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
            && Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }

    // A form that is being sent would lose its data on the way through Studio; its method may have been stripped, its content type is not.
    private bool IsPlainNavigation() =>
        Request.Headers["Sec-Fetch-Mode"] == "navigate" && string.IsNullOrEmpty(Request.ContentType);

    private bool IsAuthorizedProxyRequest(string? providedValue)
    {
        if (string.IsNullOrWhiteSpace(publishedAppsConfig.RuntimeProxyAuthKey))
        {
            return false;
        }

        if (providedValue is null)
        {
            return false;
        }

        var providedBytes = Encoding.UTF8.GetBytes(providedValue);
        var expectedBytes = Encoding.UTF8.GetBytes(publishedAppsConfig.RuntimeProxyAuthKey);
        return CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }
}
