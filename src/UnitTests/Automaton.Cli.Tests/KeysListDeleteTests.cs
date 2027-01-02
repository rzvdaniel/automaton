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
    public void LogoutSaysTheKeyStillWorksAndHowToDeleteIt()
        => Assert.That(LogoutCommandHandler.KeyStillWorks("https://api.example.com"),
            Does.Contain("still works").And.Contain("automaton keys delete ID --server https://api.example.com"));

    private sealed class FakeServer : HttpMessageHandler
    {
        private bool deleted;
        internal int LimitedFor { get; init; }

        internal AutomatonApiClient Client(string? key = null)
            => new(new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri("https://api.example.com/") }, key);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Answer(request));

        private HttpResponseMessage Answer(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/install/password-link")
            {
                var limited = Json(HttpStatusCode.TooManyRequests, "{\"message\":\"Too many requests. Please try again later.\"}");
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
