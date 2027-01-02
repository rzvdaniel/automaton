using System.CommandLine;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Automaton.Cli.Commands;
using Automaton.Cli.Services;
using NUnit.Framework;

namespace Automaton.Cli.Tests;

[TestFixture]
public sealed class KeysListDeleteTests
{
    private static readonly Guid KeyId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Test]
    public async Task ListShowsNameScopeAndDateButNeverTheKey()
    {
        using var server = new FakeServer();
        using var client = server.Client();

        var text = KeysCommand.FormatList(await KeysCommand.ListAsync(client, "a@b.c", "pw"));

        Assert.That(text, Does.Contain(KeyId.ToString()).And.Contain("laptop (developer), created 2027-01-02, never used"));
        Assert.That(text, Does.Not.Contain("ak_secret"));
    }

    [Test]
    public async Task DeletedKeyIsRefusedByTheServer()
    {
        using var server = new FakeServer();
        using var client = server.Client();
        using var withKey = server.Client("ak_secret");
        await withKey.GetUserProfileAsync();

        await KeysCommand.DeleteAsync(client, "a@b.c", "pw", KeyId);

        Assert.That(async () => await withKey.GetUserProfileAsync(), Throws.TypeOf<HttpRequestException>());
        Assert.That(async () => await KeysCommand.DeleteAsync(client, "a@b.c", "pw", KeyId), Throws.InvalidOperationException.With.Message.Contains("keys list"));
    }

    [TestCase(2520, "Too many requests. Try again in 42 minutes.")]
    [TestCase(45, "Too many requests. Try again in 45 seconds.")]
    [TestCase(1, "Too many requests. Try again in 1 second.")]
    [TestCase(null, "Too many requests. Please try again later.")]
    public void RefusedPasswordLinkSaysHowLongToWait(int? seconds, string expected)
    {
        using var server = new FakeServer { LimitedFor = seconds ?? 0 };
        using var client = server.Client();

        var error = Assert.ThrowsAsync<HttpRequestException>(() => client.CreatePasswordLinkAsync("a@b.c", "setup"));

        Assert.That(error!.Message, Is.EqualTo(expected));
    }

    [Test]
    public void AnotherReasonForTheLimitIsKept()
    {
        using var server = new FakeServer { LimitedFor = 1, Reason = "Multipart upload capacity is busy." };
        using var client = server.Client();

        var error = Assert.ThrowsAsync<HttpRequestException>(() => client.CreatePasswordLinkAsync("a@b.c", "setup"));

        Assert.That(error!.Message, Is.EqualTo("Multipart upload capacity is busy. Try again in 1 second."));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RefusedPasswordLinkCommandPrintsTheWaitingTime(bool asJson)
    {
        using var port = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var address = $"http://localhost:{((IPEndPoint)port.LocalEndpoint).Port}/";
        port.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add(address);
        listener.Start();
        var answer = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            context.Response.StatusCode = 429;
            context.Response.Headers["Retry-After"] = "2520";
            context.Response.Close(Encoding.UTF8.GetBytes("{\"message\":\"Too many requests. Please try again later.\"}"), false);
        });
        var directory = Directory.CreateTempSubdirectory().FullName;
        Directory.CreateDirectory(Path.Combine(directory, "secrets"));
        await File.WriteAllTextAsync(Path.Combine(directory, "secrets", "setup-token"), "setup");
        string[] arguments = ["password-link", "--email", "a@b.c", "--config-dir", directory, "--server", address];

        var (output, exitCode) = await CaptureAsync(() => ServerCommand.Build(new ConfigService()).InvokeAsync(asJson ? [.. arguments, "--json"] : arguments));
        await answer;
        Directory.Delete(directory, recursive: true);

        Assert.That(exitCode, Is.EqualTo(1));
        Assert.That(output, Does.Contain("Too many requests. Try again in 42 minutes.").And.Contain(asJson ? "\"error\"" : "Too"));
    }

    [TestCase("{\"server\":\"https://a.example.com\",\"apiKey\":\"test-key\"}", false)]
    [TestCase("not json", true)]
    public async Task LogoutClearsCredentialsThatDoNotResolve_AndSaysTheKeyStillWorks(string stored, bool all)
    {
        var directory = Directory.CreateTempSubdirectory().FullName;
        var file = Path.Combine(directory, "config.json");
        await File.WriteAllTextAsync(file, stored);
        var before = (Environment.GetEnvironmentVariable("AUTOMATON_CONFIG_DIR"), Environment.GetEnvironmentVariable("AUTOMATON_SERVER"));
        Environment.SetEnvironmentVariable("AUTOMATON_CONFIG_DIR", directory);
        Environment.SetEnvironmentVariable("AUTOMATON_SERVER", "https://b.example.com");
        try
        {
            var (output, _) = await CaptureAsync(async () => { await LogoutCommandHandler.HandleAsync(new ConfigService(), false, all, true); return 0; });

            Assert.That(File.Exists(file) ? await File.ReadAllTextAsync(file) : "", Does.Not.Contain("test-key").And.Not.Contain("not json"));
            Assert.That(output, Does.Contain("still works").And.Contain("automaton keys delete ID"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUTOMATON_CONFIG_DIR", before.Item1);
            Environment.SetEnvironmentVariable("AUTOMATON_SERVER", before.Item2);
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<(string Output, int ExitCode)> CaptureAsync(Func<Task<int>> run)
    {
        var (output, error) = (Console.Out, Console.Error);
        using var text = new StringWriter();
        Console.SetOut(text);
        Console.SetError(text);
        try
        {
            var exitCode = await run();
            return (text.ToString(), exitCode);
        }
        finally
        {
            Console.SetOut(output);
            Console.SetError(error);
        }
    }

    private sealed class FakeServer : HttpMessageHandler
    {
        private bool deleted;
        internal int LimitedFor { get; init; }
        internal string Reason { get; init; } = "Too many requests. Please try again later.";

        internal AutomatonApiClient Client(string? key = null)
            => new(new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri("https://api.example.com/") }, key);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Answer(request));

        private HttpResponseMessage Answer(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/install/password-link")
            {
                var limited = Json(HttpStatusCode.TooManyRequests, $"{{\"message\":\"{Reason}\"}}");
                if (LimitedFor > 0) limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(LimitedFor));
                return limited;
            }
            if (path == "/api/Account/LoginUser") return Json(HttpStatusCode.OK, "{\"accessToken\":\"session\"}");
            if (request.Headers.Authorization?.Parameter != "session")
                return Json(deleted ? HttpStatusCode.Unauthorized : HttpStatusCode.OK, "{}");
            if (request.Method == HttpMethod.Delete)
            {
                var found = !deleted && path == $"/api/ApiKeys/{KeyId}";
                deleted = true;
                return new HttpResponseMessage(found ? HttpStatusCode.NoContent : HttpStatusCode.NotFound);
            }
            return Json(HttpStatusCode.OK,
                $"[{{\"id\":\"{KeyId}\",\"name\":\"laptop\",\"keyPrefix\":\"ak_secret\",\"scope\":\"Developer\",\"createdAt\":\"2027-01-02T08:00:00Z\",\"lastUsedAt\":null}}]");
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body)
            => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
