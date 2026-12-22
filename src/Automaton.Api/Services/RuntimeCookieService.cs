using System.Security.Cryptography;
using System.Text.Json;
using Automaton.Api.Config;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace Automaton.Api.Services;

public static class RuntimeCookieConstants
{
    private const string CookieNamePrefix = "automaton_runtime_";
    public const string AccessScope = "restricted-runtime";
    public const string AppIdHeader = "X-App-Id";
    public const string ProxyAuthHeader = "X-Automaton-Runtime-Auth";

    public static string GetCookieName(Guid appId) => $"{CookieNamePrefix}{appId:N}";
}

public sealed class RuntimeCookieValidationResult
{
    private RuntimeCookieValidationResult(bool isValid, Guid userId, Guid appId, DateTimeOffset expiresAtUtc, Guid? sessionId = null, bool isRenewalDue = false)
    {
        SessionId = sessionId;
        IsRenewalDue = isRenewalDue;
        IsValid = isValid;
        UserId = userId;
        AppId = appId;
        ExpiresAtUtc = expiresAtUtc;
    }

    public bool IsValid { get; }
    public Guid UserId { get; }
    public Guid AppId { get; }
    public DateTimeOffset ExpiresAtUtc { get; }

    /// <summary>The Studio sign-in the cookie ends with; the caller checks that it is still alive.</summary>
    public Guid? SessionId { get; }

    /// <summary>The next page load should pass through Studio, which renews the sign-in for people who only use the app.</summary>
    public bool IsRenewalDue { get; }

    public static RuntimeCookieValidationResult Valid(Guid userId, Guid appId, DateTimeOffset expiresAtUtc, Guid? sessionId = null, bool isRenewalDue = false) =>
        new(true, userId, appId, expiresAtUtc, sessionId, isRenewalDue);

    public static RuntimeCookieValidationResult Invalid() =>
        new(false, Guid.Empty, Guid.Empty, DateTimeOffset.MinValue);
}

internal sealed record RuntimeCookiePayload(
    Guid UserId,
    Guid AppId,
    string AccessScope,
    DateTimeOffset ExpiresAtUtc,
    string TokenVersion,
    Guid? SessionId = null);

public class RuntimeCookieService
{
    private static readonly TimeSpan RuntimeCookieLifetime = TimeSpan.FromMinutes(10);

    // The cookie itself outlives the sign-in; whether that is still alive is asked on every check.
    private static readonly TimeSpan SessionCookieLifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan RenewAfter = TimeSpan.FromDays(1);
    private const string CurrentTokenVersion = "1";
    // An older server does not check the sign-in, so after a rollback it must refuse these long cookies.
    private const string SessionTokenVersion = "2";

    private readonly IDataProtector dataProtector;
    private readonly PublishedAppsConfig publishedAppsConfig;

    public RuntimeCookieService(
        IDataProtectionProvider dataProtectionProvider,
        IOptions<PublishedAppsConfig> publishedAppsConfig)
    {
        dataProtector = dataProtectionProvider.CreateProtector("Automaton.RuntimeCookie.v1");
        this.publishedAppsConfig = publishedAppsConfig.Value;
    }

    /// <summary>Without a Studio sign-in to end with, such as for an API key, the cookie is short.</summary>
    public static DateTimeOffset GetDefaultExpiry(Guid? sessionId = null) => DateTimeOffset.UtcNow.Add(sessionId is null ? RuntimeCookieLifetime : SessionCookieLifetime);

    public string CreateRuntimeCookie(Guid appId, Guid userId, DateTimeOffset? expiry = null, Guid? sessionId = null)
    {
        var expiresAtUtc = expiry ?? GetDefaultExpiry(sessionId);
        var payload = new RuntimeCookiePayload(
            userId,
            appId,
            RuntimeCookieConstants.AccessScope,
            expiresAtUtc,
            sessionId is null ? CurrentTokenVersion : SessionTokenVersion,
            sessionId);

        return dataProtector.Protect(JsonSerializer.Serialize(payload));
    }

    public RuntimeCookieValidationResult ValidateRuntimeCookie(string? cookie, Guid appId)
    {
        if (string.IsNullOrWhiteSpace(cookie))
        {
            return RuntimeCookieValidationResult.Invalid();
        }

        try
        {
            var json = dataProtector.Unprotect(cookie);
            var payload = JsonSerializer.Deserialize<RuntimeCookiePayload>(json);
            if (payload is null ||
                payload.AppId != appId ||
                payload.UserId == Guid.Empty ||
                payload.ExpiresAtUtc <= DateTimeOffset.UtcNow ||
                !string.Equals(payload.AccessScope, RuntimeCookieConstants.AccessScope, StringComparison.Ordinal) ||
                !string.Equals(payload.TokenVersion, payload.SessionId is null ? CurrentTokenVersion : SessionTokenVersion, StringComparison.Ordinal))
            {
                return RuntimeCookieValidationResult.Invalid();
            }

            return RuntimeCookieValidationResult.Valid(payload.UserId, payload.AppId, payload.ExpiresAtUtc, payload.SessionId,
                payload.SessionId is not null && payload.ExpiresAtUtc - DateTimeOffset.UtcNow < SessionCookieLifetime - RenewAfter);
        }
        catch (Exception ex) when (IsInvalidRuntimeCookieException(ex))
        {
            return RuntimeCookieValidationResult.Invalid();
        }
    }

    public void ClearRuntimeCookie(HttpResponse response, Guid appId, HttpRequest request)
    {
        response.Cookies.Delete(RuntimeCookieConstants.GetCookieName(appId), BuildRuntimeCookieOptions(appId, request, DateTimeOffset.UtcNow));
    }

    public CookieOptions BuildRuntimeCookieOptions(Guid appId, HttpRequest request, DateTimeOffset expiresAtUtc)
    {
        var options = new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            MaxAge = GetCookieMaxAge(expiresAtUtc),
            Expires = expiresAtUtc
        };

        var cookieDomain = TryInferCookieDomain(publishedAppsConfig.ApiBaseUrl, publishedAppsConfig.PublicBaseUrl);
        if (cookieDomain is not null)
        {
            options.Domain = cookieDomain;
        }

        return options;
    }

    private static TimeSpan GetCookieMaxAge(DateTimeOffset expiresAtUtc)
    {
        var maxAge = expiresAtUtc - DateTimeOffset.UtcNow;
        return maxAge > TimeSpan.Zero ? maxAge : TimeSpan.Zero;
    }

    private static string? TryInferCookieDomain(string? apiBaseUrl, string? runtimeBaseUrl)
    {
        if (!TryGetHost(apiBaseUrl, out var apiHost) ||
            !TryGetHost(runtimeBaseUrl, out var runtimeHost) ||
            IsLocalhost(apiHost) ||
            IsLocalhost(runtimeHost) ||
            string.Equals(apiHost, runtimeHost, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var apiParts = apiHost.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var runtimeParts = runtimeHost.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (apiParts.Length < 3 ||
            runtimeParts.Length < 3 ||
            apiParts.Length != runtimeParts.Length)
        {
            return null;
        }

        var apiParent = string.Join('.', apiParts.Skip(1));
        var runtimeParent = string.Join('.', runtimeParts.Skip(1));
        if (!string.Equals(apiParent, runtimeParent, StringComparison.OrdinalIgnoreCase) ||
            !LooksLikeCookieDomainParent(apiParent))
        {
            return null;
        }

        return $".{apiParent}";
    }

    private static bool TryGetHost(string? baseUrl, out string host)
    {
        host = string.Empty;
        if (string.IsNullOrWhiteSpace(baseUrl) ||
            !Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        host = uri.Host;
        return true;
    }

    // Accepts the shared parent of the API and app hosts, such as automaton.monster or runner-01.automaton.monster
    // (standalone installs live under a subdomain), but not a bare public suffix like co.uk.
    private static bool LooksLikeCookieDomainParent(string domain)
    {
        var parts = domain.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || parts.Any(part => part.Length < 2)) return false;
        return !(parts.Length == 2 && parts[1].Length == 2 &&
                 parts[0] is "co" or "com" or "org" or "net" or "gov" or "edu" or "ac");
    }

    private static bool IsLocalhost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("::1", StringComparison.OrdinalIgnoreCase);

    // Cookie input is attacker-controlled. Validation must fail closed instead of surfacing parser/protection errors.
    private static bool IsInvalidRuntimeCookieException(Exception exception) =>
        exception is CryptographicException or
        JsonException or
        FormatException or
        InvalidOperationException or
        NotSupportedException;
}
