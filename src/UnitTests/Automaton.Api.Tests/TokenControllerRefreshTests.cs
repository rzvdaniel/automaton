using Automaton.Api.Entities;
using System.Net;
using System.Text;
using Automaton.Api.Application.Queries;
using Automaton.Api.Application.Queries.Handlers;
using Automaton.Api.Authentication;
using Automaton.Api.Controllers;
using Automaton.Api.Data;
using Automaton.Api.Middleware;
using Automaton.Api.Services;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class TokenControllerRefreshTests
{
    private IHost host = null!;
    private HttpClient client = null!;
    private string dbName = null!;
    private string expiredTokenValue = null!;
    private string revokedTokenValue = null!;

    [SetUp]
    public async Task SetUp()
    {
        dbName = $"TokenControllerRefreshTests-{Guid.NewGuid():N}";
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:RefreshTokenLifetime"] = "7",
            })
            .Build();

        host = await new HostBuilder().ConfigureWebHost(web => web
            .UseEnvironment(Environments.Production)
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddSingleton<IConfiguration>(config);
                services.AddSingleton<ConfigurationService>();
                services.AddDbContext<ApplicationDbContext>(options => options.UseInMemoryDatabase(dbName));
                services.AddScoped<IJwtService>(_ => null!);
                services.AddScoped<UsersService>(_ => null!);
                services.AddMediatR(cfg => cfg.RegisterServicesFromAssemblyContaining<RefreshAccessTokenQueryHandler>());
                services.AddControllers(options => options.Filters.Add<GlobalExceptionFilter>())
                    .AddApplicationPart(typeof(TokenController).Assembly);
            })
            .Configure(app =>
            {
                app.UseMiddleware<ExceptionHandlingMiddleware>();
                app.UseRouting();
                app.UseEndpoints(endpoints => endpoints.MapControllers());
            })).StartAsync();

        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var expired = new RefreshToken(Guid.NewGuid(), SignInOrigin.Password, dayToExpire: -1);
            var revoked = new RefreshToken(Guid.NewGuid(), SignInOrigin.Password, dayToExpire: 4);
            revoked.Revoke();

            expiredTokenValue = expired.Token;
            revokedTokenValue = revoked.Token;

            db.Set<RefreshToken>().AddRange(expired, revoked);
            await db.SaveChangesAsync();
        }

        client = host.GetTestClient();
    }

    [TearDown]
    public void TearDown()
    {
        client.Dispose();
        host.Dispose();
    }

    [Test]
    public async Task RefreshAccessToken_EmptyBody_Returns400WithoutInternalDetails()
    {
        using var content = new StringContent(string.Empty, Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/Token/RefreshAccessToken", content);
        var body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        AssertNoInternalDetails(body);
    }

    [Test]
    public async Task RefreshAccessToken_MalformedJson_Returns400WithoutInternalDetails()
    {
        using var content = new StringContent("{not-json", Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/Token/RefreshAccessToken", content);
        var body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        AssertNoInternalDetails(body);
    }

    [Test]
    public async Task RefreshAccessToken_EmptyJsonObject_Returns401WithoutInternalDetails()
    {
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/Token/RefreshAccessToken", content);
        var body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        AssertNoInternalDetails(body);
    }

    [Test]
    public async Task RefreshAccessToken_GarbageToken_Returns401WithoutInternalDetails()
    {
        using var content = new StringContent("{\"token\":\"not-a-real-refresh-token\"}", Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/Token/RefreshAccessToken", content);
        var body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        AssertNoInternalDetails(body);
    }

    [Test]
    public async Task RefreshAccessToken_ExpiredToken_Returns401WithoutInternalDetails()
    {
        using var content = new StringContent($"{{\"token\":\"{expiredTokenValue}\"}}", Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/Token/RefreshAccessToken", content);
        var body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        AssertNoInternalDetails(body);
    }

    [Test]
    public async Task ATokenAnotherTabHasReplaced_LeavesTheNewCookieAlone_AndAnExpiredOneIsCleared()
    {
        async Task<bool> ClearsCookieAsync(string token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/Token/RefreshAccessToken") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            request.Headers.Add("Cookie", $"automaton_refresh_token={Uri.EscapeDataString(token)}");
            var response = await client.SendAsync(request);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            return response.Headers.Contains("Set-Cookie");
        }

        Assert.That(await ClearsCookieAsync(Convert.ToBase64String(new byte[32])), Is.False);
        Assert.That(await ClearsCookieAsync(expiredTokenValue), Is.True);
        Assert.That(await ClearsCookieAsync(revokedTokenValue), Is.True);
    }

    [Test]
    public async Task RefreshAccessToken_RevokedToken_Returns401WithoutInternalDetails()
    {
        using var content = new StringContent($"{{\"token\":\"{revokedTokenValue}\"}}", Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/Token/RefreshAccessToken", content);
        var body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        AssertNoInternalDetails(body);
    }

    [TestCase("a\\u0000b")]
    [TestCase("' OR '1'='1")]
    public async Task RefreshAccessToken_MalformedTokenValue_Returns401WithoutInternalDetails(string token)
    {
        using var content = new StringContent($"{{\"token\":\"{token}\"}}", Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/Token/RefreshAccessToken", content);
        var body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        AssertNoInternalDetails(body);
    }

    [Test]
    public async Task RefreshAccessToken_HugeToken_Returns401WithoutInternalDetails()
    {
        using var content = new StringContent($"{{\"token\":\"{new string('A', 100_000)}\"}}", Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/Token/RefreshAccessToken", content);
        var body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        AssertNoInternalDetails(body);
    }

    private static void AssertNoInternalDetails(string body)
    {
        Assert.That(body, Does.Not.Contain("Exception"));
        Assert.That(body, Does.Not.Contain("StackTrace"));
        Assert.That(body, Does.Not.Contain("Automaton.Api"));
        Assert.That(body, Does.Not.Contain("Internal Server Error"));
        Assert.That(body, Does.Not.Contain("An unexpected error occurred"));
    }
}
