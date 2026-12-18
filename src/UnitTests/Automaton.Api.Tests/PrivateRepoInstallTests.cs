using System.IO.Compression;
using System.Net;
using Automaton.Api.Data;
using Automaton.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Automaton.Api.Tests;

[TestFixture]
public class PrivateRepoInstallTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private const string Token = "ghp_secret_value_for_tests";

    [Test]
    public async Task APrivateRepo_ResolvesAndDownloadsOnlyWithTheToken_AndAPublicRepoNeedsNone()
    {
        var calls = new List<(string Host, string? Auth)>();
        var handler = new Stub(request =>
        {
            var auth = request.Headers.Authorization?.ToString();
            calls.Add((request.RequestUri!.Host, auth));
            var isPrivate = request.RequestUri.AbsolutePath.Contains("/priv/");
            if (isPrivate && auth != "Bearer " + Token) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (request.RequestUri.AbsolutePath.Contains("/commits/")) return Text(Commit);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Zip()) };
        });
        var installer = Installer(handler);

        var source = await installer.ResolveUrlAsync("https://github.com/acme/priv", default, Token);
        using var privatePackage = await installer.DownloadAsync(source, default, Token);
        var publicSource = await installer.ResolveUrlAsync("https://github.com/acme/pub", default);
        using var publicPackage = await installer.DownloadAsync(publicSource, default);

        Assert.That(source.Commit, Is.EqualTo(Commit));
        Assert.That(calls.Where(call => call.Auth is not null).Select(call => call.Host).Distinct(), Is.EquivalentTo(new[] { "api.github.com" }));
        Assert.That(calls.Skip(2).All(call => call.Auth is null), Is.True);
    }

    [Test]
    public void AMissingTokenOrUnreadableRepo_SaysNotFoundOrNoReadAccess_WithoutTheToken()
    {
        var installer = Installer(new Stub(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));

        var withoutToken = Assert.ThrowsAsync<ArgumentException>(() => installer.ResolveUrlAsync("https://github.com/acme/priv", default));
        var withToken = Assert.ThrowsAsync<ArgumentException>(() => installer.DownloadAsync(new("acme/priv", "", Commit), default, Token));

        Assert.That(withoutToken!.Message, Does.Contain("not found, or the token has no read access"));
        Assert.That(withToken!.Message, Does.Contain("not found, or the token has no read access").And.Not.Contain(Token));
    }

    [Test]
    public async Task ARedirectToAnotherHost_IsFollowedWithoutTheToken()
    {
        var seen = new List<(string Host, string? Auth)>();
        var handler = new Stub(request =>
        {
            seen.Add((request.RequestUri!.Host, request.Headers.Authorization?.ToString()));
            if (request.RequestUri.Host == "api.github.com")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://evil.example.com/archive.zip");
                return redirect;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Zip()) };
        });

        using var package = await Installer(handler).DownloadAsync(new("acme/priv", "", Commit), default, Token);

        Assert.That(seen, Is.EqualTo(new (string, string?)[] { ("api.github.com", "Bearer " + Token), ("evil.example.com", null) }));
    }

    [Test]
    public async Task ARedirectToTheArchiveHost_KeepsTheToken()
    {
        var seen = new List<(string Host, string? Auth)>();
        var handler = new Stub(request =>
        {
            seen.Add((request.RequestUri!.Host, request.Headers.Authorization?.ToString()));
            if (request.RequestUri.Host == "api.github.com")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://codeload.github.com/acme/priv/legacy.zip/" + Commit);
                return redirect;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Zip()) };
        });

        using var package = await Installer(handler).DownloadAsync(new("acme/priv", "", Commit), default, Token);

        Assert.That(seen[1], Is.EqualTo(("codeload.github.com", "Bearer " + Token)));
    }

    private static AppCatalogInstallService Installer(HttpMessageHandler handler)
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Catalog:MinimumRefreshSeconds"] = "0" }).Build();
        var factory = new Factory(handler);
        var catalog = new AppCatalogService(db, factory, config, NullLogger<AppCatalogService>.Instance, new CatalogSourceStore(db, null!));
        return new AppCatalogInstallService(db, null!, null!, null!, null!, null!, factory, config, catalog);
    }

    private static HttpResponseMessage Text(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value) };

    private static byte[] Zip()
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(archive.CreateEntry("acme-" + Commit + "/automaton.json").Open()))
            writer.Write("{\"name\":\"App\"}");
        return stream.ToArray();
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
