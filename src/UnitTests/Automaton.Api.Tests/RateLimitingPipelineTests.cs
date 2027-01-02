using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Automaton.Api.Constants;
using Automaton.Api.Application.Commands;
using Automaton.Api.Security;
using Automaton.Api.Middleware;

namespace Automaton.Api.Tests;

[TestFixture]
public class RateLimitingPipelineTests
{
    [Test]
    public async Task GlobalAnonymousRateLimiter_Returns429AfterConfiguredLimit()
    {
        using var host = await CreateHostAsync(configureOptions: options =>
        {
            options.GlobalAnonymous = new RateLimitPolicyOptions(3, 60);
        });
        var client = host.GetTestClient();

        HttpResponseMessage? blockedResponse = null;
        for (var i = 0; i < 4; i++)
        {
            blockedResponse = await client.GetAsync("/test-auth/global-anonymous");
        }

        Assert.That(blockedResponse, Is.Not.Null);
        Assert.That(blockedResponse!.StatusCode, Is.EqualTo((HttpStatusCode)429));
        Assert.That(blockedResponse.Headers.TryGetValues("Retry-After", out _), Is.True);
        await AssertGenericTooManyRequestsResponse(blockedResponse);
    }

    [Test]
    public async Task RefusedRequest_SaysTheTimeThatIsLeftInTheWindow()
    {
        using var host = await CreateHostAsync(configureOptions: options => options.GlobalAnonymous = new RateLimitPolicyOptions(1, 3600));
        var client = host.GetTestClient();

        await client.GetAsync("/test-auth/global-anonymous");
        await Task.Delay(1200);
        var blocked = await client.GetAsync("/test-auth/global-anonymous");

        Assert.That(blocked.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
        Assert.That(blocked.Headers.RetryAfter?.Delta?.TotalSeconds, Is.InRange(3500, 3599));
    }

    [Test]
    public async Task RefusedClient_IsAcceptedAgainInTheNextWindow_AndLimitedThereToo()
    {
        using var host = await CreateHostAsync(configureOptions: options => options.GlobalAnonymous = new RateLimitPolicyOptions(1, 2));
        var client = host.GetTestClient();
        async Task<(HttpStatusCode Status, double? Wait)> Call()
        {
            var response = await client.GetAsync("/test-auth/global-anonymous");
            return (response.StatusCode, response.Headers.RetryAfter?.Delta?.TotalSeconds);
        }

        for (var window = 0; window < 2; window++)
        {
            Assert.That((await Call()).Status, Is.Not.EqualTo(HttpStatusCode.TooManyRequests), $"window {window}");
            var refused = await Call();
            Assert.That(refused.Status, Is.EqualTo(HttpStatusCode.TooManyRequests), $"window {window}");
            Assert.That(refused.Wait, Is.InRange(1, 2));
            await Task.Delay(TimeSpan.FromSeconds(refused.Wait!.Value + 0.5));
        }
    }

    [Test]
    public async Task RunnerApiCalls_WithAnAcceptedKeyHaveTheirOwnBucket_ButAnyOtherKeyValueDoesNot()
    {
        using var host = await CreateHostAsync(configureOptions: options =>
        {
            options.GlobalAnonymous = new RateLimitPolicyOptions(3, 60);
            options.RunnerApi = new RateLimitPolicyOptions(50, 60);
        });
        var client = host.GetTestClient();
        Task<HttpResponseMessage> Poll(string key)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "/api/host-container-executions/x/result");
            request.Headers.Add("X-API-Key", key);
            return client.SendAsync(request);
        }

        // A header value nobody accepted keeps the normal limit, so it cannot be used to guess keys faster.
        var unknown = new List<HttpStatusCode>();
        for (var i = 0; i < 6; i++) unknown.Add((await Poll("not-a-real-key")).StatusCode);
        Assert.That(unknown, Has.Some.EqualTo((HttpStatusCode)429));

        // A key that authentication has accepted: a Runner polling many times is not limited at the anonymous limit.
        RateLimitedApiKeys.Remember(host.Services.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(), "runner-key");
        for (var i = 0; i < 20; i++)
            Assert.That((await Poll("runner-key")).StatusCode, Is.Not.EqualTo((HttpStatusCode)429), $"poll {i}");
    }

    [Test]
    public async Task AppStaticAssets_DoNotUseUpTheGeneralLimit_ButOtherAppAndApiRequestsStillDo()
    {
        using var host = await CreateHostAsync(configureOptions: options =>
        {
            options.GlobalAnonymous = new RateLimitPolicyOptions(3, 60);
            options.AppStaticAssets = new RateLimitPolicyOptions(50, 60);
        });
        var client = host.GetTestClient();

        for (var i = 0; i < 20; i++)
        {
            var asset = await client.GetAsync($"/runtime-tunnel/apps/a/targets/b/assets/chunk-{i}.js");
            Assert.That(asset.StatusCode, Is.Not.EqualTo((HttpStatusCode)429), $"asset {i}");
        }

        // The assets did not consume the general allowance: three calls still pass, the fourth is limited.
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++) codes.Add((await client.GetAsync("/test-auth/global-anonymous")).StatusCode);
        Assert.That(codes.Take(3), Has.All.EqualTo(HttpStatusCode.OK));
        Assert.That(codes[3], Is.EqualTo((HttpStatusCode)429));

        // A data request through the same app, and an asset-looking path on the API, keep the normal limit.
        var data = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++) data.Add((await client.GetAsync("/runtime-tunnel/apps/a/targets/b/api/items")).StatusCode);
        Assert.That(data, Has.Some.EqualTo((HttpStatusCode)429));
        var api = await client.GetAsync("/api/something/file.js");
        Assert.That(api.StatusCode, Is.EqualTo((HttpStatusCode)429));
    }

    [Test]
    public async Task ProxySignInChecksForApps_UseTheirOwnBucket_AndDoNotUseUpTheGeneralLimit()
    {
        using var host = await CreateHostAsync(configureOptions: options =>
        {
            options.GlobalAnonymous = new RateLimitPolicyOptions(3, 60);
            options.AppStaticAssets = new RateLimitPolicyOptions(50, 60);
        });
        var client = host.GetTestClient();

        for (var i = 0; i < 20; i++)
            Assert.That((await client.GetAsync("/internal/runtime/auth")).StatusCode, Is.Not.EqualTo((HttpStatusCode)429), $"check {i}");

        var general = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++) general.Add((await client.GetAsync("/test-auth/global-anonymous")).StatusCode);
        Assert.That(general.Take(3), Has.All.EqualTo(HttpStatusCode.OK));
        Assert.That(general[3], Is.EqualTo((HttpStatusCode)429));
    }

    [Test]
    public async Task GlobalAuthenticatedRateLimiter_Returns429AfterConfiguredLimitPerUser()
    {
        using var host = await CreateHostAsync(configureOptions: options =>
        {
            options.GlobalAuthenticated = new RateLimitPolicyOptions(3, 60);
        });
        var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-User", "user-1");

        HttpResponseMessage? blockedResponse = null;
        for (var i = 0; i < 4; i++)
        {
            blockedResponse = await client.GetAsync("/test-auth/global-authenticated");
        }

        Assert.That(blockedResponse, Is.Not.Null);
        Assert.That(blockedResponse!.StatusCode, Is.EqualTo((HttpStatusCode)429));
        Assert.That(blockedResponse.Headers.TryGetValues("Retry-After", out _), Is.True);
        await AssertGenericTooManyRequestsResponse(blockedResponse);
    }

    [Test]
    public async Task GlobalAuthenticatedRateLimiter_UsesSeparateBucketsPerUser()
    {
        using var host = await CreateHostAsync(configureOptions: options =>
        {
            options.GlobalAuthenticated = new RateLimitPolicyOptions(2, 60);
        });

        var firstClient = host.GetTestClient();
        firstClient.DefaultRequestHeaders.Add("X-Test-User", "user-1");

        var secondClient = host.GetTestClient();
        secondClient.DefaultRequestHeaders.Add("X-Test-User", "user-2");

        var firstResponse = await firstClient.GetAsync("/test-auth/global-authenticated");
        var secondResponse = await secondClient.GetAsync("/test-auth/global-authenticated");

        Assert.That(firstResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(secondResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task GlobalRateLimiter_DoesNotCountASignedInUserAgainstTheVisitorsOfTheSameAddress()
    {
        using var host = await CreateHostAsync(configureOptions: options =>
        {
            options.GlobalAnonymous = new RateLimitPolicyOptions(1, 60);
            options.GlobalAuthenticated = new RateLimitPolicyOptions(3, 60);
        });
        var visitor = host.GetTestClient();
        var user = host.GetTestClient();
        user.DefaultRequestHeaders.Add("X-Test-User", "user-1");

        await visitor.GetAsync("/test-auth/global-anonymous");
        var blockedVisitor = await visitor.GetAsync("/test-auth/global-anonymous");
        var userStatuses = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            userStatuses.Add((await user.GetAsync("/test-auth/global-authenticated")).StatusCode);
        }

        Assert.That(blockedVisitor.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
        Assert.That(userStatuses.Take(3), Has.All.EqualTo(HttpStatusCode.OK));
        Assert.That(userStatuses[3], Is.EqualTo(HttpStatusCode.TooManyRequests));
    }

    [Test]
    public async Task GlobalRateLimiter_CoversACallbackThatAuthenticationAnswersItself()
    {
        using var host = await CreateHostAsync(configureOptions: options =>
        {
            options.GlobalAnonymous = new RateLimitPolicyOptions(2, 60);
        });
        var client = host.GetTestClient();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
        {
            statuses.Add((await client.GetAsync(TestCallbackHandler.Path)).StatusCode);
        }

        Assert.That(statuses, Is.EqualTo(new[] { HttpStatusCode.Accepted, HttpStatusCode.Accepted, HttpStatusCode.TooManyRequests }));
    }

    [Test]
    public async Task LoginRateLimiter_Returns429AfterFifthRequest()
    {
        using var host = await CreateHostAsync();
        var client = host.GetTestClient();

        HttpResponseMessage? blockedResponse = null;
        for (var i = 0; i < 6; i++)
        {
            blockedResponse = await client.PostAsJsonAsync("/test-auth/login", new
            {
                email = "user@example.com",
                password = "pw"
            });
        }

        Assert.That(blockedResponse, Is.Not.Null);
        Assert.That(blockedResponse!.StatusCode, Is.EqualTo((HttpStatusCode)429));
        Assert.That(blockedResponse.Headers.TryGetValues("Retry-After", out _), Is.True);
        await AssertGenericTooManyRequestsResponse(blockedResponse);
    }

    [Test]
    public async Task ForgotPasswordEmailThrottle_Returns429AfterThirdRequestForSameEmail()
    {
        using var host = await CreateHostAsync();
        var client = host.GetTestClient();

        HttpResponseMessage? blockedResponse = null;
        for (var i = 0; i < 4; i++)
        {
            blockedResponse = await client.PostAsJsonAsync("/test-auth/forgot-password", new
            {
                email = "user@example.com"
            });
        }

        Assert.That(blockedResponse, Is.Not.Null);
        Assert.That(blockedResponse!.StatusCode, Is.EqualTo((HttpStatusCode)429));
        Assert.That(blockedResponse.Headers.TryGetValues("Retry-After", out _), Is.True);
        await AssertGenericTooManyRequestsResponse(blockedResponse);
    }

    [Test]
    public async Task ResetPasswordRateLimiter_Returns429AfterFifthRequest()
    {
        using var host = await CreateHostAsync();
        var client = host.GetTestClient();

        HttpResponseMessage? blockedResponse = null;
        for (var i = 0; i < 6; i++)
        {
            blockedResponse = await client.PostAsJsonAsync("/test-auth/reset-password", new
            {
                email = "user@example.com",
                password = "Password123!",
                code = "reset-code"
            });
        }

        Assert.That(blockedResponse, Is.Not.Null);
        Assert.That(blockedResponse!.StatusCode, Is.EqualTo((HttpStatusCode)429));
        Assert.That(blockedResponse.Headers.TryGetValues("Retry-After", out _), Is.True);
        await AssertGenericTooManyRequestsResponse(blockedResponse);
    }

    [Test]
    public async Task RefreshTokenRateLimiter_Returns429AfterThirtiethRequest()
    {
        using var host = await CreateHostAsync();
        var client = host.GetTestClient();

        HttpResponseMessage? blockedResponse = null;
        for (var i = 0; i < 31; i++)
        {
            blockedResponse = await client.PostAsJsonAsync("/test-auth/refresh-token", new
            {
                token = "refresh-token"
            });
        }

        Assert.That(blockedResponse, Is.Not.Null);
        Assert.That(blockedResponse!.StatusCode, Is.EqualTo((HttpStatusCode)429));
        Assert.That(blockedResponse.Headers.TryGetValues("Retry-After", out _), Is.True);
        await AssertGenericTooManyRequestsResponse(blockedResponse);
    }

    [Test]
    public async Task ApiKeyValidationRateLimiter_Returns429AfterTwentiethRequest()
    {
        using var host = await CreateHostAsync();
        var client = host.GetTestClient();

        HttpResponseMessage? blockedResponse = null;
        for (var i = 0; i < 21; i++)
        {
            blockedResponse = await client.PostAsJsonAsync("/test-auth/apikey-validate", new
            {
                apiKey = "ak_runner_test"
            });
        }

        Assert.That(blockedResponse, Is.Not.Null);
        Assert.That(blockedResponse!.StatusCode, Is.EqualTo((HttpStatusCode)429));
        Assert.That(blockedResponse.Headers.TryGetValues("Retry-After", out _), Is.True);
        await AssertGenericTooManyRequestsResponse(blockedResponse);
    }

    [Test]
    public async Task PublicAppControllerExecutionRateLimiter_Returns429AfterTenthRequest()
    {
        using var host = await CreateHostAsync();
        var client = host.GetTestClient();

        HttpResponseMessage? blockedResponse = null;
        for (var i = 0; i < 11; i++)
        {
            blockedResponse = await client.PostAsJsonAsync("/test-auth/public/controller-execute", new
            {
                value = "test"
            });
        }

        Assert.That(blockedResponse, Is.Not.Null);
        Assert.That(blockedResponse!.StatusCode, Is.EqualTo((HttpStatusCode)429));
        Assert.That(blockedResponse.Headers.TryGetValues("Retry-After", out _), Is.True);
        await AssertGenericTooManyRequestsResponse(blockedResponse);
    }

    [Test]
    public async Task PublicAppFlowExecutionRateLimiter_Returns429AfterTenthRequest()
    {
        using var host = await CreateHostAsync();
        var client = host.GetTestClient();

        HttpResponseMessage? blockedResponse = null;
        for (var i = 0; i < 11; i++)
        {
            blockedResponse = await client.PostAsJsonAsync("/test-auth/public/flow-execute", new
            {
                value = "test"
            });
        }

        Assert.That(blockedResponse, Is.Not.Null);
        Assert.That(blockedResponse!.StatusCode, Is.EqualTo((HttpStatusCode)429));
        Assert.That(blockedResponse.Headers.TryGetValues("Retry-After", out _), Is.True);
        await AssertGenericTooManyRequestsResponse(blockedResponse);
    }

    [Test]
    public async Task PublicAppStepExecutionRateLimiter_Returns429AfterTenthRequest()
    {
        using var host = await CreateHostAsync();
        var client = host.GetTestClient();

        HttpResponseMessage? blockedResponse = null;
        for (var i = 0; i < 11; i++)
        {
            blockedResponse = await client.PostAsJsonAsync("/test-auth/public/step-execute", new
            {
                value = "test"
            });
        }

        Assert.That(blockedResponse, Is.Not.Null);
        Assert.That(blockedResponse!.StatusCode, Is.EqualTo((HttpStatusCode)429));
        Assert.That(blockedResponse.Headers.TryGetValues("Retry-After", out _), Is.True);
        await AssertGenericTooManyRequestsResponse(blockedResponse);
    }

    [Test]
    public async Task TwoFactorStateReads_DoNotUseUpCodeAttempts_AndTheEleventhCodeAttemptStillGets429()
    {
        using var host = await CreateHostAsync();
        var client = host.GetTestClient();

        for (var i = 0; i < 30; i++)
            Assert.That((await client.GetAsync("/test-auth/two-factor")).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        HttpResponseMessage? last = null;
        for (var i = 0; i < 11; i++)
            last = await client.PostAsync("/test-auth/two-factor", null);
        Assert.That(last!.StatusCode, Is.EqualTo((HttpStatusCode)429));
    }

    [Test]
    public async Task CompanySignInReads_DoNotUseUpTheStartLimit_AndStartKeepsItsOwn()
    {
        using var host = await CreateHostAsync();
        var client = host.GetTestClient();

        foreach (var path in new[] { "/test-auth/company/provider", "/test-auth/company/link" })
            for (var i = 0; i < 30; i++)
                Assert.That((await client.GetAsync(path)).StatusCode, Is.EqualTo(HttpStatusCode.OK), path);

        HttpResponseMessage? last = null;
        for (var i = 0; i < 21; i++)
            last = await client.GetAsync("/test-auth/company/start");
        Assert.That(last!.StatusCode, Is.EqualTo((HttpStatusCode)429));
    }

    private static async Task<IHost> CreateHostAsync(Action<RateLimitingOptions>? configureOptions = null)
    {
        var host = await new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder.UseTestServer();
                webBuilder.ConfigureServices(services => ConfigureServices(services, configureOptions));
                webBuilder.Configure(ConfigurePipeline);
            })
            .StartAsync();

        return host;
    }

    private static void ConfigureServices(
        IServiceCollection services,
        Action<RateLimitingOptions>? configureOptions)
    {
        services
            .AddAuthentication(TestAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(
                TestAuthenticationHandler.SchemeName,
                _ => { })
            .AddScheme<AuthenticationSchemeOptions, TestCallbackHandler>("callback", _ => { });
        services.AddAuthorization();
        services.AddControllers().AddApplicationPart(typeof(TestAuthRateLimitController).Assembly);
        services.AddAutomatonRateLimiting();
        if (configureOptions is not null)
        {
            services.Configure(configureOptions);
        }
    }

    private static void ConfigurePipeline(IApplicationBuilder app)
    {
        app.UseRouting();
        app.UseRateLimiterPerUser();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseEndpoints(endpoints => endpoints.MapControllers());
    }

    private static async Task AssertGenericTooManyRequestsResponse(HttpResponseMessage response)
    {
        var content = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(content);
        var message = json.RootElement.GetProperty("message").GetString();

        Assert.That(message, Is.EqualTo("Too many requests. Please try again later."));
    }
}

[ApiController]
[Route("test-auth")]
public class TestAuthRateLimitController : ControllerBase
{
    [HttpGet("global-anonymous")]
    public IActionResult GlobalAnonymous()
    {
        return Ok();
    }

    [HttpGet("global-authenticated")]
    [Authorize(AuthenticationSchemes = TestAuthenticationHandler.SchemeName)]
    public IActionResult GlobalAuthenticated()
    {
        return Ok();
    }

    [HttpPost("login")]
    [EnableRateLimiting(RateLimitPolicyNames.AuthLogin)]
    [EmailRateLimit("auth:login:email", 10, 900)]
    public IActionResult Login([FromBody] SignInUserCommand command)
    {
        return Ok(new { email = command.Email });
    }

    [HttpPost("forgot-password")]
    [EnableRateLimiting(RateLimitPolicyNames.AuthForgotPassword)]
    [EmailRateLimit("auth:forgot-password:email", 3, 3600)]
    public IActionResult ForgotPassword([FromBody] ForgotUserPasswordCommand command)
    {
        return NoContent();
    }

    [HttpPost("reset-password")]
    [EnableRateLimiting(RateLimitPolicyNames.AuthResetPassword)]
    public IActionResult ResetPassword([FromBody] TestResetPasswordCommand command)
    {
        return NoContent();
    }

    [HttpPost("refresh-token")]
    [EnableRateLimiting(RateLimitPolicyNames.AuthRefreshToken)]
    public IActionResult RefreshToken([FromBody] RefreshAccessTokenCommand command)
    {
        return Ok(new { token = command.Token });
    }

    [HttpPost("apikey-validate")]
    [EnableRateLimiting(RateLimitPolicyNames.ApiKeyValidation)]
    public IActionResult ValidateApiKey([FromBody] TestValidateApiKeyRequest request)
    {
        return Ok(new { request.ApiKey });
    }

    [HttpPost("public/controller-execute")]
    [EnableRateLimiting(RateLimitPolicyNames.PublicAppControllerExecution)]
    public IActionResult PublicControllerExecute([FromBody] TestPublicExecutionRequest request)
    {
        return Ok(new { request.Value });
    }

    [HttpPost("public/flow-execute")]
    [EnableRateLimiting(RateLimitPolicyNames.PublicAppFlowExecution)]
    public IActionResult PublicFlowExecute([FromBody] TestPublicExecutionRequest request)
    {
        return Ok(new { request.Value });
    }

    [HttpPost("public/step-execute")]
    [EnableRateLimiting(RateLimitPolicyNames.PublicAppStepExecution)]
    public IActionResult PublicStepExecute([FromBody] TestPublicExecutionRequest request)
    {
        return Ok(new { request.Value });
    }
}

[ApiController]
[Route("test-auth/two-factor")]
[EnableRateLimiting(RateLimitPolicyNames.AuthTwoFactor)]
public class TestTwoFactorRateLimitController : ControllerBase
{
    [HttpGet]
    [EnableRateLimiting(RateLimitPolicyNames.AuthStateRead)]
    public IActionResult Status() => Ok();

    [HttpPost]
    public IActionResult Verify() => Unauthorized();
}

[ApiController]
[Route("test-auth/company")]
[EnableRateLimiting(RateLimitPolicyNames.AuthCompanySignIn)]
public class TestCompanyRateLimitController : ControllerBase
{
    [HttpGet("provider")]
    [EnableRateLimiting(RateLimitPolicyNames.AuthStateRead)]
    public IActionResult Provider() => Ok();

    [HttpGet("link")]
    [EnableRateLimiting(RateLimitPolicyNames.AuthStateRead)]
    public IActionResult Link() => Ok();

    [HttpGet("start")]
    public IActionResult Start() => Ok();
}

public class TestValidateApiKeyRequest
{
    public required string ApiKey { get; set; }
}

public class TestResetPasswordCommand
{
    public required string Email { get; set; }
    public required string Password { get; set; }
    public required string Code { get; set; }
}

public class TestPublicExecutionRequest
{
    public required string Value { get; set; }
}

public class TestAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "TestAuth";

    public TestAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("X-Test-User", out var testUserHeader) ||
            string.IsNullOrWhiteSpace(testUserHeader))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, testUserHeader.ToString()),
            new Claim(ClaimTypes.Name, testUserHeader.ToString())
        };

        var identity = new ClaimsIdentity(claims, SchemeName);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, SchemeName);

        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}

public class TestCallbackHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder), IAuthenticationRequestHandler
{
    public const string Path = "/test-auth/callback";

    public Task<bool> HandleRequestAsync()
    {
        if (Request.Path != Path) return Task.FromResult(false);
        Response.StatusCode = StatusCodes.Status202Accepted;
        return Task.FromResult(true);
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());
}
