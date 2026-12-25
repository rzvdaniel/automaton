using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Automaton.Api.Controllers.Admin;
using Automaton.Api.Authentication;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Extensions;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Api.Services.CompanySignIn;
using Automaton.Api.Services.Interfaces;
using Automaton.Identity.TwoFactor;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Automaton.Api.Tests;

internal sealed class CompanySignInTestHost : IAsyncDisposable
{
    public const string Secret = "provider-secret";
    public const string TestTenant = "contoso-tenant";

    private readonly IHost host;
    private readonly SqliteConnection connection;

    public TestOidcProvider Provider { get; }
    public HttpClient Client { get; }
    public List<string> Logs { get; }
    public List<string> Audit { get; }

    private CompanySignInTestHost(IHost host, SqliteConnection connection, TestOidcProvider provider, List<string> logs, List<string> audit)
    {
        this.host = host;
        this.connection = connection;
        Provider = provider;
        Logs = logs;
        Audit = audit;
        Client = host.GetTestClient();
    }

    public static async Task<CompanySignInTestHost> StartAsync(bool preview = true, string websiteUrl = "")
    {
        var provider = await TestOidcProvider.StartAsync();
        var logs = new List<string>();
        var audit = new List<string>();
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services => ConfigureServices(services, provider, preview, connection, logs, audit, websiteUrl));
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseCompanySignInGate();
                app.UseAuthentication();
                app.UseAuthorization();
                app.UseEndpoints(endpoints => endpoints.MapControllers());
            });
        }).StartAsync();
        using (var scope = host.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureCreatedAsync();
        return new CompanySignInTestHost(host, connection, provider, logs, audit);
    }

    private static void ConfigureServices(IServiceCollection services, TestOidcProvider provider, bool preview, SqliteConnection connection, List<string> logs, List<string> audit, string websiteUrl)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CompanySignIn:Preview"] = preview.ToString(),
            ["CompanySignIn:MicrosoftAuthority"] = provider.AuthorityTemplate
        }).Build();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(new ListLoggerProvider(logs)));
        services.AddDataProtection();
        services.AddHttpContextAccessor();
        services.AddScoped<UserContextService>();
        services.AddSingleton<IAuditEventService>(new ListAudit(audit));
        services.AddDbContext<ApplicationDbContext>(options => options.UseSqlite(connection), ServiceLifetime.Scoped);
        services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, HeaderAuthHandler>("Test", _ => { });
        services.AddAutomatonTwoFactor();
        services.AddIdentityCore<ApplicationUser>().AddRoles<ApplicationRole>().AddEntityFrameworkStores<ApplicationDbContext>().AddSignInManager().AddDefaultTokenProviders();
        services.AddScoped<PasswordSignInService>();
        services.AddScoped<ISessionIssuer, TestSessions>();
        services.AddSingleton<ITwoFactorAudit, TestTwoFactorAudit>();
        services.AddSingleton<ITwoFactorSecretProtector, TestTwoFactorProtector>();
        services.AddSingleton(new ConfigurationService(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["AppConfig:RefreshTokenLifetime"] = "4", ["AppConfig:WebsiteUrl"] = websiteUrl }).Build()));
        services.AddCompanySignIn(configuration);
        services.Configure<OpenIdConnectOptions>(CompanySignInPaths.LoginScheme, options =>
        {
            options.BackchannelHttpHandler = provider.Handler;
            options.RequireHttpsMetadata = false;
        });
        services.Configure<OpenIdConnectOptions>(CompanySignInPaths.TestScheme, options =>
        {
            options.BackchannelHttpHandler = provider.Handler;
            options.RequireHttpsMetadata = false;
        });
        services.AddAuthorization();
        services.AddControllers().AddApplicationPart(typeof(AdminCompanySignInController).Assembly);
    }

    public IServiceProvider Services => host.Services;

    public ApplicationDbContext OpenDatabase() => host.Services.CreateScope().ServiceProvider.GetRequiredService<ApplicationDbContext>();

    public static void AddIdentity(HttpRequestMessage request, Guid? user, Guid? session)
    {
        if (user is not null) request.Headers.Add("X-Test-User", user.Value.ToString());
        if (session is not null) request.Headers.Add("X-Test-Session", session.Value.ToString("N"));
    }

    public HttpRequestMessage Request(HttpMethod method, string url, string? role = "SysAdmin", object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (role is not null) request.Headers.Add("X-Test-Role", role);
        if (body is not null) request.Content = JsonContent.Create(body);
        return request;
    }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string? role = "SysAdmin", object? body = null, Guid? user = null, Guid? session = null)
    {
        var request = Request(method, url, role, body);
        AddIdentity(request, user, session);
        return await Client.SendAsync(request);
    }

    public Task<HttpResponseMessage> SaveAsync(string tenant = TestTenant, string clientId = "client-1", string secret = Secret, string provider = "Microsoft") =>
        SendAsync(HttpMethod.Put, CompanySignInPaths.AdminRoute, body: new CompanySignInSaveRequest(provider, tenant, clientId, secret));

    public async Task<(string? Location, HttpResponseMessage Last)> RunTestSignInAsync()
    {
        var started = await SendAsync(HttpMethod.Post, CompanySignInPaths.AdminRoute + "/test");
        var startUrl = (await started.Content.ReadFromJsonAsync<CompanySignInTestStart>())!.StartUrl;
        var challenge = await Client.GetAsync(startUrl);
        Assert.That(challenge.StatusCode, Is.EqualTo(HttpStatusCode.Redirect), "start must send the browser to the provider");
        var cookies = string.Join("; ", challenge.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));
        var atProvider = await Provider.Client.GetAsync(challenge.Headers.Location!);
        var callback = new HttpRequestMessage(HttpMethod.Get, atProvider.Headers.Location!.PathAndQuery);
        callback.Headers.Add("Cookie", cookies);
        var finished = await Client.SendAsync(callback);
        return (finished.Headers.Location?.OriginalString, finished);
    }

    public async Task<HttpResponseMessage> RunSignInAsync(string startUrl = CompanySignInPaths.Start, string? role = null, Guid? user = null, Guid? session = null, string? cookie = null)
    {
        var request = Request(HttpMethod.Get, startUrl, role);
        AddIdentity(request, user, session);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        var challenge = await Client.SendAsync(request);
        Assert.That(challenge.StatusCode, Is.EqualTo(HttpStatusCode.Redirect), "start must send the browser to the provider");
        var cookies = string.Join("; ", challenge.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));
        var atProvider = await Provider.Client.GetAsync(challenge.Headers.Location!);
        var callback = new HttpRequestMessage(HttpMethod.Get, atProvider.Headers.Location!.PathAndQuery);
        callback.Headers.Add("Cookie", cookies);
        return await Client.SendAsync(callback);
    }

    public async Task<HttpResponseMessage> ExchangeAsync(HttpResponseMessage callback, string? ticketCookie = null)
    {
        var cookie = ticketCookie ?? TicketCookieOf(callback) ?? string.Empty;
        var request = new HttpRequestMessage(HttpMethod.Post, CompanySignInPaths.Exchange);
        if (cookie.Length > 0) request.Headers.Add("Cookie", cookie);
        return await Client.SendAsync(request);
    }

    public static string? LinkBindingOf(HttpResponseMessage started) =>
        started.Headers.GetValues("Set-Cookie").Select(v => v.Split(';')[0]).FirstOrDefault(v => v.StartsWith(CompanySignInPaths.LinkBindingCookie + "="));

    public static string? TicketCookieOf(HttpResponseMessage callback) =>
        callback.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.Select(v => v.Split(';')[0]).FirstOrDefault(v => v.StartsWith(CompanySignInPaths.TicketCookie + "=") && v.Length > CompanySignInPaths.TicketCookie.Length + 1)
            : null;

    public async Task SetUpWorkingAsync(string tenant = TestTenant, string clientId = "client-1")
    {
        Assert.That((await SaveAsync(tenant, clientId)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var (location, _) = await RunTestSignInAsync();
        Assert.That(location, Does.Contain("test=passed"));
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        host.Dispose();
        await connection.DisposeAsync();
        Provider.Dispose();
        await Task.CompletedTask;
    }

    private sealed class HeaderAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Role", out var role)) return Task.FromResult(AuthenticateResult.NoResult());
            var user = Request.Headers.TryGetValue("X-Test-User", out var id) ? id.ToString() : Guid.Empty.ToString();
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user), new(ClaimTypes.Role, role.ToString()) };
            if (Request.Headers.TryGetValue("X-Test-Session", out var session)) claims.Add(new Claim(StudioSession.ClaimType, session.ToString()));
            var identity = new ClaimsIdentity(claims, "Test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }

    private sealed class TestSessions(ApplicationDbContext db) : ISessionIssuer
    {
        public async Task<SessionGrant> IssueAsync(Guid userId, SignInOrigin origin, CancellationToken cancellationToken)
        {
            var token = new RefreshToken(userId, origin);
            db.RefreshTokens.Add(token);
            await db.SaveChangesAsync(cancellationToken);
            return new SessionGrant("access", token.Token, DateTime.UtcNow.AddMinutes(5), userId);
        }

        public Task RevokeRefreshTokensAsync(Guid userId, string? keepRefreshToken, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class TestTwoFactorAudit : ITwoFactorAudit
    {
        public Task RecordAsync(string action, Guid userId, Guid? actorId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class TestTwoFactorProtector : ITwoFactorSecretProtector
    {
        public string Protect(string plainText) => plainText;

        public string Unprotect(string protectedText) => protectedText;
    }

    private sealed class ListAudit(List<string> entries) : IAuditEventService
    {
        public Task WriteAsync(Automaton.Api.Models.AuditEventWriteRequest request, CancellationToken cancellationToken = default)
        {
            entries.Add(System.Text.Json.JsonSerializer.Serialize(request));
            return Task.CompletedTask;
        }

        public Task WriteAsync(string action, string entityType, Guid? entityId, string message, object? metadata = null,
            string outcome = "Success", bool failOnError = false, CancellationToken cancellationToken = default)
        {
            entries.Add($"{action} {message} {System.Text.Json.JsonSerializer.Serialize(metadata)}");
            return Task.CompletedTask;
        }
    }

    private sealed class ListLoggerProvider(List<string> sink) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new ListLogger(sink);

        public void Dispose() { }

        private sealed class ListLogger(List<string> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (sink) sink.Add(formatter(state, exception) + exception);
            }
        }
    }
}
