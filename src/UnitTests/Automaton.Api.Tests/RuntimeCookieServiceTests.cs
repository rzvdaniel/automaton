using Automaton.Api.Services;
using Automaton.Api.Config;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Automaton.Api.Tests;

public class RuntimeCookieServiceTests
{
    [Test]
    public void ValidateRuntimeCookie_WhenCookieMatchesApp_ReturnsUserAndApp()
    {
        var service = CreateService();
        var appId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        var cookie = service.CreateRuntimeCookie(appId, userId, DateTimeOffset.UtcNow.AddMinutes(5));
        var result = service.ValidateRuntimeCookie(cookie, appId);

        Assert.That(result.IsValid, Is.True);
        Assert.That(result.AppId, Is.EqualTo(appId));
        Assert.That(result.UserId, Is.EqualTo(userId));
    }

    [Test]
    public void ValidateRuntimeCookie_WhenCookieIsForDifferentApp_ReturnsInvalid()
    {
        var service = CreateService();
        var cookie = service.CreateRuntimeCookie(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(5));

        var result = service.ValidateRuntimeCookie(cookie, Guid.NewGuid());

        Assert.That(result.IsValid, Is.False);
    }

    [Test]
    public void ValidateRuntimeCookie_WhenCookieIsExpired_ReturnsInvalid()
    {
        var service = CreateService();
        var appId = Guid.NewGuid();
        var cookie = service.CreateRuntimeCookie(appId, Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(-1));

        var result = service.ValidateRuntimeCookie(cookie, appId);

        Assert.That(result.IsValid, Is.False);
    }

    [Test]
    public void ACookieOfASignIn_HasAVersionAnOlderServerRefuses()
    {
        var provider = DataProtectionProvider.Create(Directory.CreateTempSubdirectory("automaton-runtime-cookie-version-"));
        var cookie = CreateService(provider: provider).CreateRuntimeCookie(Guid.NewGuid(), Guid.NewGuid(), sessionId: Guid.NewGuid());

        var payload = provider.CreateProtector("Automaton.RuntimeCookie.v1").Unprotect(cookie);

        Assert.That(payload, Does.Contain("\"TokenVersion\":\"2\""));
    }

    [Test]
    public void ValidateRuntimeCookie_WhenProtectedPayloadIsNotJson_ReturnsInvalid()
    {
        var provider = DataProtectionProvider.Create(Directory.CreateTempSubdirectory("automaton-runtime-cookie-invalid-"));
        var service = CreateService(provider: provider);
        var invalidCookie = provider
            .CreateProtector("Automaton.RuntimeCookie.v1")
            .Protect("not-json");

        var result = service.ValidateRuntimeCookie(invalidCookie, Guid.NewGuid());

        Assert.That(result.IsValid, Is.False);
    }

    [Test]
    public void BuildRuntimeCookieOptions_WhenApiAndRuntimeHostsAreSiblings_ScopesCookieToSharedParentDomain()
    {
        var service = CreateService(
            apiBaseUrl: "https://api.automaton.monster",
            publicBaseUrl: "https://apps.automaton.monster");
        var appId = Guid.NewGuid();
        var expiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(5);
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString("api.automaton.monster");
        context.Request.Scheme = "https";

        var options = service.BuildRuntimeCookieOptions(appId, context.Request, expiresAtUtc);

        Assert.That(options.HttpOnly, Is.True);
        Assert.That(options.Secure, Is.True);
        Assert.That(options.SameSite, Is.EqualTo(SameSiteMode.Lax));
        Assert.That(options.Path, Is.EqualTo("/"));
        Assert.That(RuntimeCookieConstants.GetCookieName(appId), Is.EqualTo($"automaton_runtime_{appId:N}"));
        Assert.That(options.Domain, Is.EqualTo(".automaton.monster"));
        Assert.That(options.Expires, Is.EqualTo(expiresAtUtc));
        Assert.That(options.MaxAge, Is.Not.Null);
        Assert.That(options.MaxAge!.Value, Is.LessThanOrEqualTo(TimeSpan.FromMinutes(5)));
        Assert.That(options.MaxAge!.Value, Is.GreaterThan(TimeSpan.FromMinutes(4)));
    }

    [Test]
    public void GetCookieName_IsAppSpecific()
    {
        var appA = Guid.NewGuid();
        var appB = Guid.NewGuid();

        Assert.That(RuntimeCookieConstants.GetCookieName(appA), Is.Not.EqualTo(RuntimeCookieConstants.GetCookieName(appB)));
        Assert.That(RuntimeCookieConstants.GetCookieName(appA), Does.Contain(appA.ToString("N")));
    }

    [Test]
    public void BuildRuntimeCookieOptions_WhenApiAndRuntimeHostsAreNotSiblings_DoesNotSetCookieDomain()
    {
        var service = CreateService(
            apiBaseUrl: "https://api.automaton.monster",
            publicBaseUrl: "https://apps.example.net");
        var appId = Guid.NewGuid();
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";

        var options = service.BuildRuntimeCookieOptions(appId, context.Request, DateTimeOffset.UtcNow.AddMinutes(5));

        Assert.That(options.Domain, Is.Null);
    }

    [Test]
    public void BuildRuntimeCookieOptions_WhenSiblingParentLooksLikePublicSuffix_DoesNotSetCookieDomain()
    {
        var service = CreateService(
            apiBaseUrl: "https://api.co.uk",
            publicBaseUrl: "https://apps.co.uk");
        var appId = Guid.NewGuid();
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";

        var options = service.BuildRuntimeCookieOptions(appId, context.Request, DateTimeOffset.UtcNow.AddMinutes(5));

        Assert.That(options.Domain, Is.Null);
    }

    [Test]
    public void BuildRuntimeCookieOptions_WhenInstallLivesUnderASubdomain_ScopesCookieToThatSubdomain()
    {
        var service = CreateService(
            apiBaseUrl: "https://api.runner-01.automaton.monster",
            publicBaseUrl: "https://apps.runner-01.automaton.monster");
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";

        var options = service.BuildRuntimeCookieOptions(Guid.NewGuid(), context.Request, DateTimeOffset.UtcNow.AddMinutes(5));

        Assert.That(options.Domain, Is.EqualTo(".runner-01.automaton.monster"));
    }

    [TestCase("api.example.co.uk", "apps.example.co.uk", ".example.co.uk")]
    [TestCase("api.com.au", "apps.com.au", null)]
    public void BuildRuntimeCookieOptions_WithCountryCodeSecondLevelDomains_OnlyScopesToRegistrableParent(
        string apiHost, string appsHost, string? expectedDomain)
    {
        var service = CreateService($"https://{apiHost}", $"https://{appsHost}");
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";

        var options = service.BuildRuntimeCookieOptions(Guid.NewGuid(), context.Request, DateTimeOffset.UtcNow.AddMinutes(5));

        Assert.That(options.Domain, Is.EqualTo(expectedDomain));
    }

    [Test]
    public void BuildRuntimeCookieOptions_WhenHostsAreLocalhost_DoesNotSetCookieDomain()
    {
        var service = CreateService();
        var appId = Guid.NewGuid();
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString("localhost", 7091);
        context.Request.Scheme = "https";

        var options = service.BuildRuntimeCookieOptions(appId, context.Request, DateTimeOffset.UtcNow.AddMinutes(5));

        Assert.That(options.Secure, Is.True);
        Assert.That(options.Domain, Is.Null);
    }

    private static RuntimeCookieService CreateService(
        string publicBaseUrl = "http://localhost:5173",
        string apiBaseUrl = "https://localhost:7091",
        IDataProtectionProvider? provider = null)
    {
        provider ??= DataProtectionProvider.Create(Directory.CreateTempSubdirectory("automaton-runtime-cookie-test-"));
        var options = Options.Create(new PublishedAppsConfig
        {
            PublicBaseUrl = publicBaseUrl,
            ApiBaseUrl = apiBaseUrl
        });

        return new RuntimeCookieService(provider, options);
    }
}
