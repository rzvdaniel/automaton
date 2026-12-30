using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Automaton.Runner.Console.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

[TestFixture(false)]
[TestFixture(true)]
public sealed class RunnerRuntimeGatewayServiceTests(bool byRouteFile)
{
    private Action syncRoutes = () => { };
    private GatewayRouteLoader? routes;
    private GatewaySites? sites;

    [TearDown]
    public void ForgetSites() => sites = null;

    private HttpClient NewClient(HttpMessageHandler? handler = null)
    {
        var client = new HttpClient(handler ?? new HttpClientHandler());
        if (byRouteFile) client.DefaultRequestHeaders.Add(RunnerGatewayAccess.SecretHeader, RunnerGatewayAccess.Secret);
        return client;
    }

    [Test]
    public async Task Gateway_ForwardsArbitraryMethodAndPreservesPathAndQuery()
    {
        var appId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var handler = new CapturingHandler();
        await using var gateway = await StartGatewayAsync(appId, targetId, handler);

        using var client = NewClient();
        using var request = new HttpRequestMessage(
            new HttpMethod("PURGE"),
            gateway.GetUri($"/orders/42?expand=items%2Fsummary"))
        {
            Content = new StringContent("payload")
        };
        using var response = await client.SendAsync(request);

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(handler.Request?.Method.Method, Is.EqualTo("PURGE"));
            Assert.That(handler.Request?.RequestUri?.PathAndQuery,
                Is.EqualTo("/orders/42?expand=items%2Fsummary"));
        });
    }

    [Test, NonParallelizable]
    public async Task AnAppPageGetsTheHeadersItLacksAndKeepsItsOwn()
    {
        const string ancestors = "'self' https://studio.example.com";
        var (appId, targetId) = (Guid.NewGuid(), Guid.NewGuid());
        var handler = new CapturingHandler();
        var previous = Environment.GetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable);
        Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, GatewaySecret);
        try
        {
            await using var gateway = await StartGatewayAsync(appId, targetId, handler);
            async Task<string> HeadersAsync(bool fromProxy, string path = "/")
            {
                using var client = new HttpClient();
                client.DefaultRequestHeaders.Add(RunnerGatewayAccess.SecretHeader, GatewaySecret);
                if (fromProxy) client.DefaultRequestHeaders.Add("X-Automaton-Frame-Ancestors", ancestors);
                using var response = await client.GetAsync(path == "/" ? gateway.GetUri(path) : gateway.GetRoot(path));
                return string.Join('|', new[] { "Content-Security-Policy", "X-Frame-Options", "X-Content-Type-Options", "Strict-Transport-Security" }
                    .Select(name => response.Headers.TryGetValues(name, out var values) ? string.Join(',', values) : "-"));
            }

            Assert.That(await HeadersAsync(fromProxy: true), Is.EqualTo($"frame-ancestors {ancestors}|-|nosniff|max-age=2592000"));
            Assert.That(handler.Request!.Headers.Contains("X-Automaton-Frame-Ancestors"), Is.False, "the app never sees it");
            Assert.That(await HeadersAsync(fromProxy: true, $"/sites/{Guid.NewGuid():D}/"), Is.EqualTo($"frame-ancestors {ancestors}|-|nosniff|max-age=2592000"), "a site");
            Assert.That(await HeadersAsync(fromProxy: false), Is.EqualTo("-|-|-|-"), "the API adds them itself");

            handler.ResponseFactory = _ => Task.FromResult(Own(("X-Frame-Options", "DENY"), ("Strict-Transport-Security", "max-age=5")));
            Assert.That(await HeadersAsync(fromProxy: true), Is.EqualTo("-|DENY|nosniff|max-age=5"));
            handler.ResponseFactory = _ => Task.FromResult(Own(("Content-Security-Policy", "frame-ancestors *")));
            Assert.That(await HeadersAsync(fromProxy: true), Is.EqualTo("frame-ancestors *|-|nosniff|max-age=2592000"));
            handler.ResponseFactory = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            Assert.That(await HeadersAsync(fromProxy: true), Is.EqualTo("-|-|-|-"), "the browser keeps the headers of the page it has");
        }
        finally
        {
            Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, previous);
        }

        static HttpResponseMessage Own(params (string Name, string Value)[] headers)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("page") };
            foreach (var (name, value) in headers) response.Headers.Add(name, value);
            return response;
        }
    }

    [Test]
    public async Task AnAppCannotReportARejectedApiKey()
    {
        var (appId, targetId) = (Guid.NewGuid(), Guid.NewGuid());
        var handler = new CapturingHandler();
        handler.ResponseFactory = _ =>
        {
            var answer = new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("no") };
            answer.Headers.Add("X-Automaton-Auth-Failure", "api-key");
            answer.Headers.Add("X-Own", "kept");
            return Task.FromResult(answer);
        };
        await using var gateway = await StartGatewayAsync(appId, targetId, handler);
        using var client = NewClient();
        using var response = await client.GetAsync(gateway.GetUri("/"));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(response.Headers.Contains("X-Own"), Is.True);
        Assert.That(response.Headers.Contains("X-Automaton-Auth-Failure"), Is.False);
    }

    [Test]
    public async Task GatewayReachesAnAppOnItsOwnNetworkByContainerNameAndPort()
    {
        var appId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var handler = new CapturingHandler();
        await using var gateway = await StartGatewayAsync(appId, targetId, handler, "172.30.0.1", "automaton-app-x");

        using var client = NewClient();
        using var response = await client.GetAsync(gateway.GetUri("/health"));

        Assert.That(handler.Request?.RequestUri?.Host, Is.EqualTo("automaton-app-x"));
        Assert.That(handler.Request?.RequestUri?.Port, Is.EqualTo(18_321));
    }

    private const string GatewaySecret = "gateway-secret-for-the-log-route";

    [Test, NonParallelizable]
    public async Task Log_route_delivers_only_posts_with_the_secret_to_the_chosen_app_and_is_refused_otherwise()
    {
        var (appId, targetId) = (Guid.NewGuid(), Guid.NewGuid());
        var handler = new CapturingHandler();
        var previous = Environment.GetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable);
        Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, GatewaySecret);
        await using var gateway = await StartGatewayAsync(appId, targetId, handler, "172.30.0.1", "automaton-app-logs");
        try
        {
            RunnerLogRoute.Choose(appId, targetId);
            syncRoutes();
            var path = $"/logs/{appId:D}/targets/{targetId:D}{RunnerLogRoute.RuntimePath}";
            using var client = new HttpClient();

            async Task<HttpStatusCode> Send(HttpMethod method, string route, string? secret)
            {
                handler.Reset();
                using var request = new HttpRequestMessage(method, gateway.GetRoot(route)) { Content = new StringContent("records") };
                if (secret is not null) request.Headers.Add(RunnerGatewayAccess.SecretHeader, secret);
                using var response = await client.SendAsync(request);
                return response.StatusCode;
            }

            Assert.That(await Send(HttpMethod.Post, path, GatewaySecret), Is.EqualTo(HttpStatusCode.OK), "the API, Worker and Runner all send this way");
            Assert.That(handler.Request?.RequestUri?.Host, Is.EqualTo("automaton-app-logs"));
            Assert.That(handler.Request?.RequestUri?.AbsolutePath, Is.EqualTo(RunnerLogRoute.RuntimePath));
            Assert.That(handler.Request!.Headers.Contains(RunnerGatewayAccess.SecretHeader), Is.False, "the app never sees the secret");

            Assert.That(await Send(HttpMethod.Post, path, null), Is.EqualTo(HttpStatusCode.Forbidden), "without the secret");
            Assert.That(await Send(HttpMethod.Post, path, "wrong-secret-wrong-secret"), Is.EqualTo(HttpStatusCode.Forbidden), "wrong secret");
            Assert.That(await Send(HttpMethod.Post, $"/logs/{appId:D}/targets/{targetId:D}/admin", GatewaySecret), Is.EqualTo(HttpStatusCode.NotFound), "another path");
            Assert.That(await Send(HttpMethod.Post, $"/logs/{Guid.NewGuid():D}/targets/{targetId:D}{RunnerLogRoute.RuntimePath}", GatewaySecret), Is.EqualTo(HttpStatusCode.NotFound), "another app");
            Assert.That(await Send(HttpMethod.Get, path, GatewaySecret), Is.EqualTo(HttpStatusCode.MethodNotAllowed), "reading");
            Assert.That(handler.Request, Is.Null, "nothing refused reached the app");
            RunnerLogRoute.Clear();
            syncRoutes();
            Assert.That(await Send(HttpMethod.Post, path, GatewaySecret), Is.EqualTo(HttpStatusCode.NotFound), "no logs app chosen");
        }
        finally
        {
            RunnerLogRoute.Clear();
            Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, previous);
        }
    }

    [Test]
    public async Task AnAppTheGatewayDoesNotKnowIsUnavailableAndTheOtherRoutesStay()
    {
        var (appId, targetId) = (Guid.NewGuid(), Guid.NewGuid());
        var handler = new CapturingHandler();
        await using var gateway = await StartGatewayAsync(appId, targetId, handler);
        using var client = NewClient();
        var version = routes?.Version;

        using var unknown = await client.GetAsync(gateway.GetRoot($"/apps/{Guid.NewGuid():D}/targets/{targetId:D}/"));
        Assert.That(unknown.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That(handler.Request, Is.Null, "no app was asked");

        using var known = await client.GetAsync(gateway.GetUri("/"));
        Assert.That(known.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(routes?.Version, Is.EqualTo(version));
    }

    [Test, NonParallelizable]
    public async Task AnAppOnlyTheRunnerKnowsIsForwardedToTheRunnerWithTheSecret()
    {
        if (!byRouteFile) Assert.Ignore("Only the gateway container has a fallback.");
        var (appId, targetId) = (Guid.NewGuid(), Guid.NewGuid());
        var handler = new CapturingHandler();
        await using var gateway = await StartGatewayAsync(appId, targetId, handler, fallback: new GatewayFallback("172.30.0.9", 8080));
        using var client = NewClient();
        var path = $"/apps/{Guid.NewGuid():D}/targets/{targetId:D}/orders/a%2Fb?x=1%202";

        using var response = await client.GetAsync(gateway.GetRoot(path));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(handler.Request?.RequestUri?.Host, Is.EqualTo("172.30.0.9"));
        Assert.That(handler.Request?.RequestUri?.PathAndQuery, Is.EqualTo(path));
        Assert.That(handler.Request!.Headers.GetValues(RunnerGatewayAccess.SecretHeader), Is.EqualTo(new[] { RunnerGatewayAccess.Secret }));

        handler.Reset();
        using var known = await client.GetAsync(gateway.GetUri("/"));
        Assert.That(handler.Request?.RequestUri?.Host, Is.Not.EqualTo("172.30.0.9"));
        Assert.That(handler.Request!.Headers.Contains(RunnerGatewayAccess.SecretHeader), Is.False, "an app never sees the secret");
    }

    [TestCase("/%252E%252E/%252E%252E/%252E%252E/B/targets/T/x", false)]
    [TestCase("/..%5C..%5C..%5CB/targets/T/x", false)]
    [TestCase("/a%3F/%252e%252e/%252e%252e/x", false)]
    [TestCase("/%25252E%25252E/x", false)]
    [TestCase("/%25252525252541/x", false)]
    [TestCase("/100%25", true)]
    [TestCase("/a%2Fb/..c/d.e", true)]
    public async Task ARequestForwardedToTheRunnerStaysInsideItsApp(string path, bool forwarded)
    {
        if (!byRouteFile) Assert.Ignore("Only the gateway container has a fallback.");
        var handler = new CapturingHandler();
        await using var gateway = await StartGatewayAsync(Guid.NewGuid(), Guid.NewGuid(), handler, fallback: new GatewayFallback("172.30.0.9", 8080));
        var app = $"/apps/{Guid.NewGuid():D}/targets/{Guid.NewGuid():D}";
        using var client = NewClient();

        using var response = await client.GetAsync(gateway.GetRoot(app + path));
        Assert.That(response.StatusCode, Is.EqualTo(forwarded ? HttpStatusCode.OK : HttpStatusCode.BadRequest));
        Assert.That(handler.Request?.RequestUri?.AbsolutePath, forwarded ? Is.EqualTo(app + path) : Is.Null);

        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader(RunnerGatewayAccess.SecretHeader, RunnerGatewayAccess.Secret);
        socket.Options.CollectHttpResponseDetails = true;
        if (!forwarded)
        {
            Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(new Uri(gateway.GetRoot(app + path).ToString().Replace("http:", "ws:")), default));
            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        }
    }

    [Test, NonParallelizable]
    public async Task AStaticSiteIsAskedInsideItsReleaseOnly()
    {
        if (!byRouteFile) Assert.Ignore("The Runner's own list is covered by the publisher's tests.");
        var (site, release) = (Guid.NewGuid(), Guid.NewGuid());
        sites = new GatewaySites("sites.net", 8080, [new GatewaySite(site, release)]);
        var handler = new CapturingHandler();
        await using var gateway = await StartGatewayAsync(Guid.NewGuid(), Guid.NewGuid(), handler, fallback: new GatewayFallback("172.30.0.9", 8080));
        using var client = NewClient();
        async Task<(HttpStatusCode, string?)> Ask(string path)
        {
            handler.Reset();
            using var response = await client.GetAsync(gateway.GetRoot(path));
            return (response.StatusCode, handler.Request?.RequestUri?.ToString());
        }
        Assert.That(await Ask($"/sites/{site:D}/a/b.css?v=1"), Is.EqualTo((HttpStatusCode.OK, $"http://sites.net:8080/{site:D}/{release:D}/a/b.css?v=1")));
        Assert.That(handler.Request!.Headers.Contains(RunnerGatewayAccess.SecretHeader), Is.False);
        foreach (var root in new[] { "", "/" }) Assert.That((await Ask($"/sites/{site:D}{root}")).Item2, Is.EqualTo($"http://sites.net:8080/{site:D}/{release:D}/"));
        foreach (var path in new[] { "/%252E%252E/x", "/..%5C..%5Cx", "/a/..%2F..%2Fx" }) Assert.That(await Ask($"/sites/{site:D}{path}"), Is.EqualTo((HttpStatusCode.BadRequest, (string?)null)), path);
        Assert.That(await Ask("/sites/x/"), Is.EqualTo((HttpStatusCode.NotFound, (string?)null)));
        var other = $"/sites/{Guid.NewGuid():D}/x";
        Assert.That(await Ask(other), Is.EqualTo((HttpStatusCode.OK, $"http://172.30.0.9:8080{other}")), "the Runner may know it");

        handler.ResponseFactory = request => request.RequestUri!.Host == "sites.net" ? throw new HttpRequestException("gone") : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        Assert.That(await Ask($"/sites/{site:D}/x"), Is.EqualTo((HttpStatusCode.OK, $"http://172.30.0.9:8080/sites/{site:D}/x")), "the Runner starts the server again");
        client.DefaultRequestHeaders.Add(RunnerRuntimeGatewayProxy.ForwardedHeader, "1");
        Assert.That((await Ask($"/sites/{site:D}/x")).Item1, Is.EqualTo(HttpStatusCode.BadGateway), "sent on only once");
        client.DefaultRequestHeaders.Remove(RunnerGatewayAccess.SecretHeader);
        Assert.That(await Ask($"/sites/{site:D}/x"), Is.EqualTo((HttpStatusCode.Forbidden, (string?)null)));
    }

    [Test, NonParallelizable]
    public async Task ARequestIsForwardedToTheRunnerOnlyOnce()
    {
        if (!byRouteFile) Assert.Ignore("Only the gateway container has a fallback.");
        var handler = new CapturingHandler();
        await using var gateway = await StartGatewayAsync(Guid.NewGuid(), Guid.NewGuid(), handler, fallback: new GatewayFallback("172.30.0.9", 8080));
        var url = gateway.GetRoot($"/apps/{Guid.NewGuid():D}/targets/{Guid.NewGuid():D}/");
        using var client = NewClient();
        using (await client.GetAsync(url)) Assert.That(handler.Request!.Headers.Contains(RunnerRuntimeGatewayProxy.ForwardedHeader));

        handler.Reset();
        client.DefaultRequestHeaders.Add(RunnerRuntimeGatewayProxy.ForwardedHeader, "1");
        using var again = await client.GetAsync(url);
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That(handler.Request, Is.Null);
        using (await client.GetAsync(gateway.GetUri("/"))) Assert.That(handler.Request!.Headers.Contains(RunnerRuntimeGatewayProxy.ForwardedHeader), Is.False, "an app never sees it");
    }

    internal const string AppServer = """
        import base64,hashlib,http.server,os
        class H(http.server.BaseHTTPRequestHandler):
            protocol_version='HTTP/1.1'
            def do_GET(s):
                name=os.environ['NAME'].encode(); key=s.headers.get('Sec-WebSocket-Key')
                if not key:
                    s.send_response(200); s.send_header('Content-Length',str(len(name))); s.end_headers(); s.wfile.write(name); return
                s.send_response(101); s.send_header('Upgrade','websocket'); s.send_header('Connection','Upgrade')
                s.send_header('Sec-WebSocket-Accept',base64.b64encode(hashlib.sha1((key+'258EAFA5-E914-47DA-95CA-C5AB0DC85B11').encode()).digest()).decode()); s.end_headers()
                s.wfile.write(bytes([0x81,len(name)])+name); s.wfile.flush(); s.rfile.read(1)
        http.server.ThreadingHTTPServer(('',8080),H).serve_forever()
        """;

    [Test, NonParallelizable]
    public async Task RealDocker_AppsOnTheirOwnNetworksAnswerThroughTheGatewayAndNotEachOther()
    {
        if (!OperatingSystem.IsLinux()) Assert.Ignore("Only a Linux host reaches container addresses.");
        if (Environment.GetEnvironmentVariable("CI") is null && !File.Exists("/var/run/docker.sock")) Assert.Ignore("Docker is not available on this host.");
        var networks = new AppNetworkService((args, _, _) => AppNetworkServiceTests.Docker(args.Skip(1).ToArray()));
        var target = Guid.NewGuid();
        var apps = new[] { Guid.NewGuid(), Guid.NewGuid() }.Select(id => (Id: id, Name: $"automaton-gateway-test-{id:N}")).ToArray();
        var addresses = new List<string>();
        try
        {
            foreach (var app in apps)
            {
                var network = await networks.CreateOrFindAsync(app.Id, target, default);
                var run = await AppNetworkServiceTests.Docker("run", "-d", "--name", app.Name, "--network", network, "-e", $"NAME={app.Name}", "python:3-alpine", "python", "-c", AppServer);
                Assert.That(run.Success, run.Error);
                addresses.Add((await AppNetworkServiceTests.Docker("inspect", "--format", "{{range .NetworkSettings.Networks}}{{.IPAddress}} {{.Gateway}}{{end}}", app.Name)).Output.Trim());
            }
            for (var i = 0; i < apps.Length; i++)
            {
                var address = addresses[i].Split(' ')[0];
                await WaitForPortAsync(address, 8080);
                await using var gateway = await StartGatewayAsync(apps[i].Id, target, new SocketsHttpHandler(), appHost: address, appPort: 8080);
                using var client = NewClient();
                Assert.That(await client.GetStringAsync(gateway.GetUri("/")), Is.EqualTo(apps[i].Name));
                using var socket = new ClientWebSocket();
                if (byRouteFile) socket.Options.SetRequestHeader(RunnerGatewayAccess.SecretHeader, RunnerGatewayAccess.Secret);
                await socket.ConnectAsync(new UriBuilder(gateway.GetUri("/live")) { Scheme = "ws" }.Uri, default);
                var buffer = new byte[256];
                var frame = await socket.ReceiveAsync(buffer, default);
                Assert.That(Encoding.UTF8.GetString(buffer, 0, frame.Count), Is.EqualTo(apps[i].Name));
            }
            var hostAddresses = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(x => x.GetIPProperties().UnicastAddresses).Select(x => x.Address)
                .Where(x => x.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(x)).Select(x => x.ToString());
            foreach (var address in hostAddresses.Append(addresses[1].Split(' ')[0]).Append(apps[1].Name).Distinct())
            {
                var reply = await AppNetworkServiceTests.Docker("exec", apps[0].Name, "wget", "-q", "-O-", "-T", "2", $"http://{address}:8080/");
                Assert.That(reply.Output, Does.Not.Contain(apps[1].Name), address);
            }
        }
        finally
        {
            foreach (var app in apps)
            {
                await AppNetworkServiceTests.Docker("rm", "-f", app.Name);
                await networks.RemoveAsync(app.Id, target, default);
            }
        }
    }

    private static async Task WaitForPortAsync(string address, int port)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { using var probe = new TcpClient(); await probe.ConnectAsync(address, port); return; }
            catch (SocketException) when (attempt < 50) { await Task.Delay(200); }
        }
    }

    [Test]
    public async Task GatewayUsesConfiguredRuntimeHostAddress()
    {
        var appId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var handler = new CapturingHandler();
        await using var gateway = await StartGatewayAsync(appId, targetId, handler, "172.30.0.1");

        using var client = NewClient();
        using var response = await client.GetAsync(gateway.GetUri("/health"));

        Assert.That(handler.Request?.RequestUri?.Host, Is.EqualTo("172.30.0.1"));
    }

    [Test]
    public async Task Gateway_ForwardsBodyWhenRequestDoesNotDeclareContentLength()
    {
        var appId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var handler = new CapturingHandler();
        await using var gateway = await StartGatewayAsync(appId, targetId, handler);

        using var client = NewClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            gateway.GetUri("/stream"))
        {
            Content = new UnknownLengthContent("streamed body")
        };
        using var response = await client.SendAsync(request);

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(handler.Body, Is.EqualTo("streamed body"));
        });
    }

    [Test]
    public async Task GatewayReturnsUpstreamRedirectWithoutFollowingIt()
    {
        var appId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var handler = new CapturingHandler
        {
            ResponseFactory = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect)
            {
                Headers = { Location = new Uri("/next?from=runtime", UriKind.Relative) },
                Content = new StringContent("redirect body")
            })
        };
        await using var gateway = await StartGatewayAsync(appId, targetId, handler);

        using var client = NewClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var response = await client.GetAsync(gateway.GetUri("/start"));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
            Assert.That(response.Headers.Location?.ToString(), Is.EqualTo("/next?from=runtime"));
            Assert.That(body, Is.EqualTo("redirect body"));
        });
    }

    [Test]
    public async Task GatewayWithASecretRefusesOtherContainersAndNeverPassesTheSecretToTheApp()
    {
        const string secret = "gateway-secret-0123456789abcdef";
        Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, secret);
        try
        {
            var handler = new CapturingHandler();
            await using var gateway = await StartGatewayAsync(Guid.NewGuid(), Guid.NewGuid(), handler);
            using var client = new HttpClient();

            // The test client connects over loopback like the Runner's own tunnel, so use the secret check endpoint
            // and the header path: without the header the probe is refused, with it the app never sees the header.
            using var refused = await client.GetAsync(new Uri(gateway.GetUri("/"), "/gateway-check"));
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

            using var withSecret = new HttpRequestMessage(HttpMethod.Get, new Uri(gateway.GetUri("/"), "/gateway-check"));
            withSecret.Headers.TryAddWithoutValidation(RunnerGatewayAccess.SecretHeader, secret);
            using var accepted = await client.SendAsync(withSecret);
            Assert.That(accepted.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

            using var overLoopback = await client.GetAsync(gateway.GetUri("/page"));
            Assert.That(overLoopback.StatusCode, Is.EqualTo(byRouteFile ? HttpStatusCode.Forbidden : HttpStatusCode.OK), "only the Runner's own tunnel needs no secret");
            handler.Reset();

            using var request = new HttpRequestMessage(HttpMethod.Get, gateway.GetUri("/page"));
            request.Headers.TryAddWithoutValidation(RunnerGatewayAccess.SecretHeader, secret);
            using var response = await client.SendAsync(request);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(handler.Request!.Headers.Contains(RunnerGatewayAccess.SecretHeader), Is.False);
        }
        finally
        {
            Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, null);
        }
    }

    [Test]
    public async Task GatewayFiltersHopByHopHeadersAndPreservesEndToEndHeaders()
    {
        var appId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var handler = new CapturingHandler
        {
            ResponseFactory = _ =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("response")
                };
                response.Headers.TryAddWithoutValidation("Connection", "X-Upstream-Hop");
                response.Headers.TryAddWithoutValidation("X-Upstream-Hop", "drop");
                response.Headers.TryAddWithoutValidation("X-End-To-End", "preserve-response");
                return Task.FromResult(response);
            }
        };
        await using var gateway = await StartGatewayAsync(appId, targetId, handler);

        using var client = NewClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, gateway.GetUri("/headers"));
        request.Headers.TryAddWithoutValidation("Connection", "X-Request-Hop");
        request.Headers.TryAddWithoutValidation("X-Request-Hop", "drop");
        request.Headers.TryAddWithoutValidation("X-End-To-End", "preserve-request");
        using var response = await client.SendAsync(request);

        Assert.Multiple(() =>
        {
            Assert.That(handler.Request, Is.Not.Null);
            Assert.That(handler.Request!.Headers.Contains("Connection"), Is.False);
            Assert.That(handler.Request.Headers.Contains("X-Request-Hop"), Is.False);
            Assert.That(handler.Request.Headers.GetValues("X-End-To-End").Single(),
                Is.EqualTo("preserve-request"));
            Assert.That(response.Headers.Contains("Connection"), Is.False);
            Assert.That(response.Headers.Contains("X-Upstream-Hop"), Is.False);
            Assert.That(response.Headers.GetValues("X-End-To-End").Single(),
                Is.EqualTo("preserve-response"));
        });
    }

    [TestCase("session=abc", "session=abc")]
    [TestCase("automaton_runtime_appA=secretA", null)]
    [TestCase("automaton_runtime_appA=secretA; automaton_runtime_appB=secretB", null)]
    [TestCase("session=abc; automaton_runtime_appA=secretA; preference=dark; automaton_runtime_appB=secretB", "session=abc; preference=dark")]
    [TestCase(" session = abc ; AUTOMATON_RUNTIME_appA = secretA ; preference = dark ", "session = abc; preference = dark")]
    public async Task GatewayFiltersPlatformRuntimeCookies(string incomingCookie, string? expectedCookie)
    {
        var appId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var handler = new CapturingHandler();
        await using var gateway = await StartGatewayAsync(appId, targetId, handler);

        using var client = NewClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, gateway.GetUri("/cookies"));
        request.Headers.TryAddWithoutValidation("Cookie", incomingCookie);
        using var response = await client.SendAsync(request);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(handler.Request, Is.Not.Null);
        Assert.That(handler.Request!.Headers.TryGetValues("Cookie", out var values)
            ? values.Single()
            : null, Is.EqualTo(expectedCookie));
    }

    private async Task<GatewayHarness> StartGatewayAsync(
        Guid appId,
        Guid targetId,
        HttpMessageHandler handler,
        string? runtimeHostAddress = null,
        string? appHost = null,
        int appPort = 18_321,
        GatewayFallback? fallback = null)
    {
        var registry = new RunnerRuntimeRegistry();
        registry.Register(appId, targetId, appPort, byRouteFile ? appHost ?? runtimeHostAddress ?? "127.0.0.1" : appHost);
        var previousPort = Environment.GetEnvironmentVariable("AUTOMATON_RUNTIME_HTTP_PORT");
        var previousRuntimeHostAddress = Environment.GetEnvironmentVariable(
            RunnerRuntimeEndpointConfiguration.HostAddressEnvironmentVariable);
        var port = GetFreePort();
        Environment.SetEnvironmentVariable("AUTOMATON_RUNTIME_HTTP_PORT", port.ToString());
        Environment.SetEnvironmentVariable(
            RunnerRuntimeEndpointConfiguration.HostAddressEnvironmentVariable,
            runtimeHostAddress);

        var previousSecret = Environment.GetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable);
        var folder = Directory.CreateTempSubdirectory("gateway-routes-");
        routes = null;
        if (byRouteFile)
        {
            if (previousSecret is null) Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, "gateway-secret-of-the-harness");
            var file = Path.Combine(folder.FullName, "routes.json");
            var writer = new GatewayRouteWriter(file, registry, (_, _) => false, NullLogger.Instance,
                () => sites is null ? null : new(sites.Published.ToDictionary(site => site.AppId, site => site.ReleaseId), new(sites.Host, sites.Port)));
            Assert.That(writer.Sync(fallback), Is.Not.Null);
            syncRoutes = () => { writer.Sync(fallback); routes!.Load(); };
            registry = new RunnerRuntimeRegistry();
            routes = new GatewayRouteLoader(file, registry, NullLogger<GatewayRouteLoader>.Instance);
            routes.Load();
        }
        var gateway = new RunnerRuntimeGatewayService(registry, new HttpClient(handler), NullLogger<RunnerRuntimeGatewayService>.Instance, routes: routes);

        try
        {
            await gateway.StartAsync(CancellationToken.None);
            return new GatewayHarness(gateway, previousPort, previousRuntimeHostAddress, previousSecret, folder, port, appId, targetId);
        }
        catch
        {
            await gateway.StopAsync(CancellationToken.None);
            Environment.SetEnvironmentVariable("AUTOMATON_RUNTIME_HTTP_PORT", previousPort);
            Environment.SetEnvironmentVariable(
                RunnerRuntimeEndpointConfiguration.HostAddressEnvironmentVariable,
                previousRuntimeHostAddress);
            throw;
        }
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class GatewayHarness(
        RunnerRuntimeGatewayService gateway,
        string? previousPort,
        string? previousRuntimeHostAddress,
        string? previousSecret,
        DirectoryInfo folder,
        int port,
        Guid appId,
        Guid targetId) : IAsyncDisposable
    {
        public Uri GetRoot(string path) => new($"http://127.0.0.1:{port}{path}");

        public Uri GetUri(string path) => new(
            $"http://127.0.0.1:{port}/apps/{appId:D}/targets/{targetId:D}{path}");

        public async ValueTask DisposeAsync()
        {
            await gateway.StopAsync(CancellationToken.None);
            folder.Delete(recursive: true);
            Environment.SetEnvironmentVariable(RunnerGatewayAccess.SecretEnvironmentVariable, previousSecret);
            Environment.SetEnvironmentVariable("AUTOMATON_RUNTIME_HTTP_PORT", previousPort);
            Environment.SetEnvironmentVariable(
                RunnerRuntimeEndpointConfiguration.HostAddressEnvironmentVariable,
                previousRuntimeHostAddress);
        }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public void Reset() => Request = null;
        public string? Body { get; private set; }
        public Func<HttpRequestMessage, Task<HttpResponseMessage>> ResponseFactory { get; set; }
            = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("runtime response")
            });

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Request = request;
            Body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return await ResponseFactory(request);
        }
    }

    private sealed class UnknownLengthContent(string value) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            await stream.WriteAsync(bytes);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
