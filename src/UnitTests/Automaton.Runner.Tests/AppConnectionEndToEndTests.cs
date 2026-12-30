using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Automaton.Api.Config;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Services;
using Automaton.Core.Enums;
using Automaton.Core.Constants;
using Automaton.Core.Models;
using Automaton.Runner.Console;
using Automaton.Runner.Console.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace Automaton.Runner.Tests;

/// <summary>One app asks another through the real API gateway, tunnel, Runner and Runner gateway; only the network between them is in memory.</summary>
[TestFixture, NonParallelizable]
public sealed class AppConnectionEndToEndTests
{
    private const string Token = "acn_the-right-token";
    private const string PortVariable = "AUTOMATON_RUNTIME_HTTP_PORT";
    private readonly Guid _stats = Guid.NewGuid(), _logs = Guid.NewGuid(), _target = Guid.NewGuid(), _runner = Guid.NewGuid(), _connection = Guid.NewGuid(), _owner = Guid.NewGuid();
    private readonly ConcurrentQueue<string> _written = new();
    private WebApplication _app = null!, _api = null!;
    private RunnerRuntimeGatewayService _gateway = null!;
    private RunnerTunnel _tunnel = null!;
    private HttpClient _client = null!;
    private TaskCompletionSource _appSawTheEnd = null!;
    private string? _previousPort;
    private int _arrived;

    [SetUp]
    public async Task SetUp()
    {
        _written.Clear();
        _appSawTheEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _app = await StartAppAsync();
        var runtimes = new RunnerRuntimeRegistry();
        runtimes.Register(_logs, _target, new Uri(_app.Urls.First()).Port, "127.0.0.1");
        var port = FreePort();
        _previousPort = Environment.GetEnvironmentVariable(PortVariable);
        Environment.SetEnvironmentVariable(PortVariable, port.ToString());
        _gateway = new(runtimes, new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }), NullLogger<RunnerRuntimeGatewayService>.Instance);
        await _gateway.StartAsync(default);
        _tunnel = new RunnerTunnel(null!, Options.Create(new TunnelForwarderConfig { RuntimeGatewayUrl = $"http://127.0.0.1:{port}" }));
        var registry = new RunnerTunnelRegistry();
        var (apiEnd, runnerEnd) = RunnerTunnelEndToEndTests.DuplexPair.Create();
        registry.Add(_runner, new TunnelConnectionStream(apiEnd), out _);
        await _tunnel.AcceptConnectionAsync(new TunnelConnectionStream(runnerEnd), default);
        _api = await StartApiAsync(registry);
        _client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri(_api.Urls.First()) };
        _client.DefaultRequestHeaders.Authorization = new("Bearer", Token);
    }

    [TearDown]
    public async Task TearDown()
    {
        _client.Dispose();
        await _api.DisposeAsync();
        await _tunnel.DisposeAsync();
        await _gateway.StopAsync(default);
        await _app.DisposeAsync();
        Environment.SetEnvironmentVariable(PortVariable, _previousPort);
    }

    [Test]
    public async Task AnAppMayAskOnlyBetweenApprovalAndRemoval()
    {
        await ChangeAsync(row => row.Offer = null);
        await RefusedAsync("not approved yet");
        await ChangeAsync(row => row.Offer = "search");
        Assert.That((await _client.GetAsync(Path("/search/all?q=1"))).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await using (var db = Database()) Assert.That((await db.AppConnections.SingleAsync()).LastUsedAtUtc, Is.Not.Null);
        await using (var db = Database())
        {
            db.AppConnections.Remove(await db.AppConnections.SingleAsync());
            await db.SaveChangesAsync();
        }
        await RefusedAsync("removed");

        async Task RefusedAsync(string why)
        {
            using var answer = await _client.GetAsync(Path("/search/all"));
            Assert.That((answer.StatusCode, await answer.Content.ReadAsStringAsync()),
                Is.EqualTo((HttpStatusCode.Forbidden, "{\"message\":\"This connection is not approved.\"}")), why);
        }
    }

    [TestCase("GET", "/search/all", 200)]
    [TestCase("GET", "/search/", 200)]
    [TestCase("GET", "/status", 200)]
    [TestCase("GET", "/search", 403)]
    [TestCase("GET", "/status/", 403)]
    [TestCase("GET", "/Search/all", 403)]
    [TestCase("GET", "/searching", 403)]
    [TestCase("HEAD", "/status", 403)]
    [TestCase("DELETE", "/search/all", 403)]
    [TestCase("OPTIONS", "/search/all", 403)]
    [TestCase("GET", "/search/../admin", 403)]
    [TestCase("GET", "/search/./all", 403)]
    [TestCase("GET", "/search/..", 403)]
    [TestCase("GET", "/search//admin", 403)]
    [TestCase("GET", "/search/%2e%2e/admin", 403)]
    [TestCase("GET", "/search/..%2fadmin", 403)]
    [TestCase("GET", "/search/a%2fb", 403)]
    [TestCase("GET", "/search/..;/admin", 403)]
    [TestCase("GET", "/search/a;b", 403)]
    [TestCase("GET", "/search/..\\admin", 403)]
    public async Task OnlyTheExactMethodAndPathGoThrough(string method, string path, int expected)
    {
        var answer = await RawAsync($"{method} {Path(path)} HTTP/1.1", $"Authorization: Bearer {Token}");

        Assert.That(answer, Does.StartWith($"HTTP/1.1 {expected} "), answer);
        Assert.That(_written.Where(line => line.StartsWith("app ")), expected == 200 ? Is.EqualTo(new[] { $"app {method} {path}" }) : Is.Empty);
    }

    [TestCase("/APP-CONNECTIONS/")]
    [TestCase("/app%2dconnections/")]
    [TestCase("/app-connections//")]
    public async Task AnotherSpellingOfTheAddressIsRefused(string prefix)
        => Assert.That(await RawAsync($"GET {Path("/search/all").Replace("/app-connections/", prefix)} HTTP/1.1", $"Authorization: Bearer {Token}"), Does.StartWith("HTTP/1.1 403 "));

    [Test]
    public async Task TheOtherAppSeesWhoAsksAndNothingElse()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Path("/search/all?q=a%20b")) { Content = new StringContent("{\"a\":1}", Encoding.UTF8, "application/json") };
        foreach (var name in new[] { "X-Automaton-App", "X_Automaton_App", "X-Automaton-Viewer-Role", "X-Automaton-Gateway-Secret", "X-Forwarded-For", "X-Forwarded-Host", "Forwarded",
            "Cookie", "X-HTTP-Method-Override", "X-Original-URL", "X-Rewrite-URL", "Origin", "X-Mine" }) request.Headers.TryAddWithoutValidation(name, "forged");
        request.Headers.TryAddWithoutValidation("Accept", "text/plain");

        using var answer = await _client.SendAsync(request);
        var seen = await SeenAsync(answer);

        Assert.That(seen["X-Automaton-App"], Is.EqualTo(_stats.ToString("D")));
        Assert.That((seen["Host"], seen["Accept"], seen["body"], seen["query"]), Is.EqualTo(($"app-{_logs:N}.apps.test", "text/plain", "{\"a\":1}", "?q=a%20b")));
        Assert.That(seen.Values, Has.None.EqualTo("forged"));
        Assert.That(seen.ContainsKey("Authorization") || seen.ContainsKey("Cookie"), Is.False);
    }

    [Test]
    public async Task AVisitorOfTheAppCannotPretendToBeAnApp()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/visit/{_logs:D}");
        request.Headers.TryAddWithoutValidation("X-Automaton-App", _stats.ToString("D"));
        request.Headers.TryAddWithoutValidation("X_Automaton_App", _stats.ToString("D"));

        var seen = await SeenAsync(await _client.SendAsync(request));

        Assert.That(seen.Keys.Where(name => name.Contains("App", StringComparison.OrdinalIgnoreCase)), Is.Empty);
    }

    [Test]
    public async Task AnAnswerCannotActOnTheAddressOfTheApi()
    {
        using var answer = await _client.GetAsync(Path("/search/headers"));
        var names = answer.Headers.Concat(answer.Content.Headers).Select(header => header.Key).ToList();

        Assert.That(names, Has.None.EqualTo("Set-Cookie").And.None.EqualTo("Clear-Site-Data").And.None.EqualTo("Service-Worker-Allowed")
            .And.None.EqualTo("Strict-Transport-Security").And.None.EqualTo("Access-Control-Allow-Origin").And.None.EqualTo("X-Automaton-Anything"));
        Assert.That(answer.Headers.GetValues("X-Content-Type-Options"), Is.EqualTo(new[] { "nosniff" }));
        Assert.That(answer.Headers.GetValues("Cache-Control"), Is.EqualTo(new[] { "no-store" }));
        Assert.That(answer.Headers.GetValues("Content-Security-Policy").Single(), Does.StartWith("sandbox;"));
        Assert.That(answer.Headers.GetValues("X-Own"), Is.EqualTo(new[] { "stays" }));
    }

    [TestCase("next", "/search/next")]
    [TestCase("/status?x=1", "/status?x=1")]
    [TestCase("http://HOST/search/next", "/search/next")]
    [TestCase("/admin", null)]
    [TestCase("../admin", null)]
    [TestCase("/search/%2e%2e/admin", null)]
    [TestCase("https://elsewhere.test/search/next", null)]
    [TestCase("//elsewhere.test/search/next", null)]
    public async Task ARedirectStaysInsideTheConnection(string location, string? expected)
    {
        var to = location.Replace("HOST", $"app-{_logs:N}.apps.test");
        using var answer = await _client.GetAsync(Path("/search/redirect?to=" + Uri.EscapeDataString(to)));

        Assert.That(answer.StatusCode, Is.EqualTo(expected is null ? HttpStatusCode.BadGateway : HttpStatusCode.Redirect));
        Assert.That(answer.Headers.Location?.OriginalString, Is.EqualTo(expected is null ? null : Path(expected)));
    }

    [Test]
    public async Task ATokenFitsOnlyItsOwnConnectionAndRepeatedWrongOnesStopOnlyThemselves()
    {
        var other = Guid.NewGuid();
        await using (var db = Database())
        {
            db.AppConnections.Add(new AppConnection { Id = other, AppId = _stats, Name = "OTHER", ProviderAppId = _logs, TokenHash = AppConnectionToken.Hash("acn_other") });
            await db.SaveChangesAsync();
        }
        async Task<HttpStatusCode> AskAsync(string? token, string query = "")
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Path("/search/all") + query);
            request.Headers.Authorization = token is null ? null : new("Bearer", token);
            if (token is null) request.Headers.TryAddWithoutValidation("X-API-Key", Token);
            _client.DefaultRequestHeaders.Authorization = null;
            using var answer = await _client.SendAsync(request);
            return answer.StatusCode;
        }

        Assert.That(await AskAsync("acn_other"), Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await AskAsync(null, $"?token={Token}&api_key={Token}"), Is.EqualTo(HttpStatusCode.Forbidden));
        for (var i = 0; i < 30; i++) await AskAsync("acn_old");
        Assert.That(await AskAsync("acn_old"), Is.EqualTo(HttpStatusCode.TooManyRequests));
        for (var i = 0; i < 300; i++) await AskAsync($"acn_{i}");
        Assert.That(_written.Count(line => line.StartsWith("log Many requests between apps with a wrong token")), Is.EqualTo(1));
        Assert.That(await AskAsync(Token), Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task WaitingWrongTokensLeaveThePlacesToOthers()
    {
        var limits = _api.Services.GetRequiredService<AppConnectionLimits>();
        for (var i = 0; i < 300; i++) limits.RecordWrong("127.0.0.1", $"wrong {i}");
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var turns = Enumerable.Range(0, 8).Select(_ => limits.CheckAsync("127.0.0.1", () => release.Task, default)).ToList();
        _arrived = 0;
        var wrong = Enumerable.Range(0, 250).Select(async i =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Path("/search/all"));
            request.Headers.Authorization = new("Bearer", $"acn_flood{i}");
            using var answer = await _client.SendAsync(request);
            return answer.StatusCode;
        }).ToList();
        for (var i = 0; i < 400 && Volatile.Read(ref _arrived) < 250; i++) await Task.Delay(25);
        await Task.Delay(200);

        using var elsewhere = new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = async (context, token) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                socket.Bind(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
                await socket.ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, token);
                return new NetworkStream(socket, ownsSocket: true);
            }
        }) { BaseAddress = _client.BaseAddress };
        elsewhere.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        try
        {
            using var answer = await elsewhere.GetAsync(Path("/search/all"));
            Assert.That((Volatile.Read(ref _arrived), answer.StatusCode), Is.EqualTo((251, HttpStatusCode.OK)));
        }
        finally { release.SetResult(true); }
        await Task.WhenAll(turns);
        Assert.That(await Task.WhenAll(wrong), Is.All.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task ChecksOfTokensRunAFewAtATime()
    {
        var limits = _api.Services.GetRequiredService<AppConnectionLimits>();
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var checks = Enumerable.Range(0, 100).Select(i => limits.CheckAsync($"10.0.0.{i}", () =>
        {
            Interlocked.Increment(ref started);
            return release.Task;
        }, default)).ToList();

        Assert.That(started, Is.EqualTo(32));
        release.SetResult(true);
        await Task.WhenAll(checks);
        Assert.That(started, Is.EqualTo(100));
    }

    [Test]
    public async Task APausedOrMissingAppIsAwayAndAPausedCallerIsRefused()
    {
        async Task<HttpStatusCode> WithAsync(Guid appId, Action<WebApp> change)
        {
            await using var db = Database();
            change(await db.WebApps.SingleAsync(app => app.Id == appId));
            await db.SaveChangesAsync();
            using var answer = await _client.GetAsync(Path("/search/all"));
            return answer.StatusCode;
        }

        Assert.That(await WithAsync(_logs, app => app.IsPaused = true), Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That(await WithAsync(_logs, app => app.IsPaused = false), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await WithAsync(_stats, app => app.IsPaused = true), Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await WithAsync(_stats, app => (app.IsPaused, app.ApplicationContractJson) = (false, ApplicationContractSerialization.Serialize(new()))),
            Is.EqualTo(HttpStatusCode.Forbidden), "no longer declared");
    }

    [Test]
    public async Task RemovingEndsARequestThatIsStillRunning()
    {
        using var answer = await _client.GetAsync(Path("/search/endless"), HttpCompletionOption.ResponseHeadersRead);
        await using var stream = await answer.Content.ReadAsStreamAsync();
        Assert.That(await stream.ReadAsync(new byte[16]), Is.GreaterThan(0));
        await ChangeAsync(row => row.ApprovedRules = []);

        Assert.That(async () => { while (await stream.ReadAsync(new byte[1024]) > 0) { } }, Throws.InstanceOf<Exception>());
        await _appSawTheEnd.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task OneAppCannotTakeEveryPlace()
    {
        using var stop = new CancellationTokenSource();
        var running = Enumerable.Range(0, 20).Select(_ => _client.GetAsync(Path("/search/endless"), HttpCompletionOption.ResponseHeadersRead, stop.Token)).ToList();
        var answers = await Task.WhenAll(running);
        Assert.That(answers.Select(answer => answer.StatusCode), Is.All.EqualTo(HttpStatusCode.OK));

        Assert.That((await _client.GetAsync(Path("/search/all"))).StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
        foreach (var answer in answers) answer.Dispose();
        var after = HttpStatusCode.TooManyRequests;
        for (var i = 0; i < 100 && after != HttpStatusCode.OK; i++, await Task.Delay(50)) after = (await _client.GetAsync(Path("/search/all"))).StatusCode;
        Assert.That(after, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task NoLogNamesThePathOrTheToken()
    {
        await _client.GetAsync(Path("/search/secret-path?q=secret-query"));
        await _client.GetAsync(Path("/admin/secret-path?q=secret-query"));
        await _client.GetAsync(Path("/search/fail-secret-path"));

        Assert.That(_written.Where(line => line.StartsWith("log ") && (line.Contains("secret-") || line.Contains(Token))), Is.Empty);
    }

    [Test]
    public async Task AWebSocketIsRefused()
        => Assert.That(await RawAsync($"GET {Path("/search/all")} HTTP/1.1", $"Authorization: Bearer {Token}", "Connection: Upgrade", "Upgrade: websocket",
            "Sec-WebSocket-Version: 13", "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ=="), Does.StartWith("HTTP/1.1 400 "));

    private static async Task<Dictionary<string, string>> SeenAsync(HttpResponseMessage answer)
        => new(JsonSerializer.Deserialize<Dictionary<string, string>>(await answer.Content.ReadAsStringAsync())!, StringComparer.OrdinalIgnoreCase);

    private string Path(string path) => $"/app-connections/{_connection:D}{path}";

    private async Task<string> RawAsync(string line, params string[] headers)
    {
        using var socket = new TcpClient();
        await socket.ConnectAsync("127.0.0.1", _client.BaseAddress!.Port);
        await using var stream = socket.GetStream();
        var close = headers.Any(header => header.StartsWith("Connection:")) ? [] : new[] { "Connection: close" };
        await stream.WriteAsync(Encoding.ASCII.GetBytes(string.Join("\r\n", [line, "Host: 127.0.0.1", .. headers, .. close, "", ""])));
        var buffer = new byte[4096];
        var read = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        return Encoding.ASCII.GetString(buffer, 0, read);
    }

    private async Task ChangeAsync(Action<AppConnection> change)
    {
        await using var db = Database();
        change(await db.AppConnections.SingleAsync());
        await db.SaveChangesAsync();
    }

    private ApplicationDbContext Database() => _api.Services.CreateScope().ServiceProvider.GetRequiredService<ApplicationDbContext>();

    private async Task<WebApplication> StartApiAsync(RunnerTunnelRegistry registry)
    {
        var database = Guid.NewGuid().ToString("N");
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders().AddProvider(new Collector(_written)).SetMinimumLevel(LogLevel.Information)
            .AddFilter("Yarp.ReverseProxy.Forwarder", LogLevel.Warning).AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddDbContext<ApplicationDbContext>(options => options.UseInMemoryDatabase(database));
        builder.Services.AddHttpForwarder();
        builder.Services.AddSingleton(registry).AddSingleton<RuntimeTunnelTargetCache>().AddSingleton<ApiInstanceIdentityService>().AddSingleton<TunnelLongLivedLimiter>();
        builder.Services.AddScoped<RuntimeTunnelService>().AddScoped<AppConnectionGateway>().AddScoped<RuntimeTunnelRequestSender>();
        builder.Services.AddSingleton(new AppConnectionLimits(new MemoryCache(new MemoryCacheOptions())) { CheckAgainEvery = TimeSpan.FromMilliseconds(100) });
        builder.Services.Configure<PublishedAppsConfig>(options => (options.ApiBaseUrl, options.PublicBaseUrl) = ("http://127.0.0.1", "https://apps.test"));
        var api = builder.Build();
        api.Use((context, next) =>
        {
            Interlocked.Increment(ref _arrived);
            return next(context);
        });
        api.UseWhen(context => AppConnectionGateway.Serves(context.Request.Path), branch => branch.Run(context =>
            context.RequestServices.GetRequiredService<AppConnectionGateway>().HandleAsync(context)));
        api.Map("/visit/{app:guid}", (HttpContext context, RuntimeTunnelRequestSender sender, Guid app)
            => sender.ProxyAsync(context, app, _target, new Automaton.Api.Entities.Runner { Id = _runner }, "search/all", staticSite: false));
        await using (var scope = api.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Runners.Add(new Automaton.Api.Entities.Runner
            {
                Id = _runner, Name = "machine", Purpose = RunnerPurposes.Managed, ApplicationProfile = RunnerApplicationProfiles.MachineManagement,
                ConnectionId = "here", LastHeartbeatAtUtc = DateTime.UtcNow, ApiCompatibilityVersion = RunnerApiCompatibilityVersions.AppTunnelOverHttp2
            });
            db.WebApps.Add(new WebApp { Id = _stats, Name = "Log Stats", ApplicationContractJson = Json(new() { Connections = [new() { Name = "LOGS", App = "logs", Offer = "search" }] }) });
            var target = AppDeploymentTarget.CreateDefault(_logs, _runner);
            (target.Id, target.GenericRuntimeDeployed) = (_target, true);
            db.WebApps.Add(new WebApp
            {
                Id = _logs, Name = "Logs", DeploymentTargets = { target }, ApplicationContractJson = Json(new()
                {
                    Offers = [new() { Name = "search", Summary = "Search", Allow = [new() { Methods = ["GET", "POST"], Path = "/search/*" }, new() { Methods = ["GET"], Path = "/status" }] }]
                })
            });
            db.WebAppUsers.Add(new WebAppUser { WebAppId = _stats, UserId = _owner });
            db.AppConnections.Add(new AppConnection
            {
                Id = _connection, AppId = _stats, Name = "LOGS", ProviderAppId = _logs, Offer = "search", TokenHash = AppConnectionToken.Hash(Token),
                ApprovedOwner = $"person:{_owner}", ApprovedRules = ["GET /search/*", "GET /status", "POST /search/*"]
            });
            await db.SaveChangesAsync();
        }
        await api.StartAsync();
        return api;
    }

    private static string Json(ApplicationContract contract) => ApplicationContractSerialization.Serialize(contract);

    private async Task<WebApplication> StartAppAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.Run(async context =>
        {
            var path = context.Features.Get<IHttpRequestFeature>()!.RawTarget.Split('?')[0];
            _written.Enqueue($"app {context.Request.Method} {path}");
            switch (path)
            {
                case "/search/headers":
                    foreach (var name in new[] { "Set-Cookie", "Clear-Site-Data", "Service-Worker-Allowed", "Strict-Transport-Security", "Access-Control-Allow-Origin", "X-Automaton-Anything" })
                        context.Response.Headers[name] = "x";
                    context.Response.Headers["X-Own"] = "stays";
                    context.Response.Headers.CacheControl = "public";
                    context.Response.Headers.ContentSecurityPolicy = "default-src *";
                    break;
                case "/search/redirect":
                    context.Response.StatusCode = 302;
                    context.Response.Headers.Location = context.Request.Query["to"];
                    break;
                case "/search/endless":
                    try
                    {
                        while (!context.RequestAborted.IsCancellationRequested)
                        {
                            await context.Response.WriteAsync("more ", context.RequestAborted);
                            await Task.Delay(20, context.RequestAborted);
                        }
                    }
                    catch (OperationCanceledException) { }
                    _appSawTheEnd.TrySetResult();
                    break;
                case "/search/fail-secret-path":
                    context.Abort();
                    break;
                default:
                    var seen = context.Request.Headers.ToDictionary(header => header.Key, header => header.Value.ToString());
                    using (var reader = new StreamReader(context.Request.Body)) seen["body"] = await reader.ReadToEndAsync();
                    seen["query"] = context.Request.QueryString.Value ?? string.Empty;
                    await context.Response.WriteAsJsonAsync(seen);
                    break;
            }
        });
        await app.StartAsync();
        return app;
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed class Collector(ConcurrentQueue<string> lines) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => lines.Enqueue($"log {formatter(state, exception)} {exception}");
        public void Dispose() { }
    }
}
