using System.Net;
using System.Net.Http.Json;
using Automaton.Api.Models;
using Automaton.Api.Services.CompanySignIn;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class CompanySignInSettingsTests
{
    private const string Route = CompanySignInPaths.AdminRoute;

    [Test]
    public async Task WithoutThePreviewValue_EveryAddressAnswers404()
    {
        await using var host = await CompanySignInTestHost.StartAsync(preview: false);
        var urls = new (HttpMethod Method, string Url)[]
        {
            (HttpMethod.Get, Route), (HttpMethod.Put, Route), (HttpMethod.Post, Route + "/test"), (HttpMethod.Delete, Route),
            (HttpMethod.Put, Route + "/require"), (HttpMethod.Get, CompanySignInPaths.TestStart + "?ticket=x"),
            (HttpMethod.Get, CompanySignInPaths.TestCallback + "?code=x&state=y")
        };
        foreach (var (method, url) in urls)
            Assert.That((await host.SendAsync(method, url)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), $"{method} {url}");
    }

    [TestCase("Admin")]
    [TestCase("User")]
    public async Task SomeoneWhoIsNotASystemAdministrator_IsRefused(string role)
    {
        await using var host = await CompanySignInTestHost.StartAsync();
        var body = new CompanySignInSaveRequest("Microsoft", "contoso", "id", "secret");
        Assert.That((await host.SendAsync(HttpMethod.Get, Route, role)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await host.SendAsync(HttpMethod.Put, Route, role, body)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await host.SendAsync(HttpMethod.Post, Route + "/test", role)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await host.SendAsync(HttpMethod.Delete, Route, role)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await host.SendAsync(HttpMethod.Put, Route + "/require", role, new CompanySignInRequireRequest(true))).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await host.SendAsync(HttpMethod.Get, Route, role: null)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(await host.OpenDatabase().CompanySignInSettings.CountAsync(), Is.Zero);
    }

    [TestCase("")]
    [TestCase("common")]
    [TestCase("Organizations")]
    [TestCase("consumers")]
    public async Task AnEmptyOrGenericTenant_IsRefused(string tenant)
    {
        await using var host = await CompanySignInTestHost.StartAsync();
        Assert.That((await host.SaveAsync(tenant)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await host.OpenDatabase().CompanySignInSettings.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task TheSecret_IsNeverReturnedOrLogged()
    {
        const string secret = "very-private-client-secret";
        await using var host = await CompanySignInTestHost.StartAsync();
        host.Provider.ExpectedSecret = "another-secret";
        var saved = await (await host.SaveAsync(secret: secret)).Content.ReadAsStringAsync();
        await host.RunTestSignInAsync();
        var read = await (await host.SendAsync(HttpMethod.Get, Route)).Content.ReadAsStringAsync();

        Assert.That(saved + read, Does.Not.Contain(secret));
        Assert.That(read, Does.Contain("\"secretIsSet\":true"));
        Assert.That(string.Join('\n', host.Logs), Does.Not.Contain(secret));
        Assert.That(string.Join('\n', host.Audit), Does.Not.Contain(secret));
        var stored = await host.OpenDatabase().CompanySignInSettings.SingleAsync();
        Assert.That(stored.ProtectedClientSecret, Does.Not.Contain(secret));
    }

    [Test]
    public async Task APassedTest_ReplacesTheWorkingSettings()
    {
        await using var host = await CompanySignInTestHost.StartAsync();
        await host.SetUpWorkingAsync(clientId: "client-1");
        await host.SaveAsync(tenant: "fabrikam-tenant", clientId: "client-2");

        var beforeTest = await State(host);
        Assert.That(beforeTest.Working!.ClientId, Is.EqualTo("client-1"));
        Assert.That(beforeTest.Waiting!.ClientId, Is.EqualTo("client-2"));

        var (location, _) = await host.RunTestSignInAsync();
        Assert.That(location, Does.Contain("test=passed"));
        var afterTest = await State(host);
        Assert.That(afterTest.Working!.ClientId, Is.EqualTo("client-2"));
        Assert.That(afterTest.Working.TenantOrDomain, Is.EqualTo("fabrikam-tenant"));
        Assert.That(afterTest.Waiting, Is.Null);
    }

    [Test]
    public async Task AWrongSecret_ChangesNothing()
    {
        await using var host = await CompanySignInTestHost.StartAsync();
        await host.SetUpWorkingAsync();
        await host.SaveAsync(clientId: "client-2", secret: "typo-secret");
        await AssertFailedAndUnchanged(host);
    }

    [Test]
    public async Task AnotherTenant_ChangesNothing()
    {
        await using var host = await CompanySignInTestHost.StartAsync();
        await host.SetUpWorkingAsync();
        await host.SaveAsync(clientId: "client-2");
        host.Provider.TenantClaim = "some-other-tenant";
        await AssertFailedAndUnchanged(host);
    }

    [Test]
    public async Task AWrongState_ChangesNothing()
    {
        await using var host = await CompanySignInTestHost.StartAsync();
        await host.SetUpWorkingAsync();
        await host.SaveAsync(clientId: "client-2");
        host.Provider.StateOverride = "not-the-state";
        var (location, _) = await host.RunTestSignInAsync();
        Assert.That(location, Does.Contain("test=failed"));
        var state = await State(host);
        Assert.That(state.Working!.ClientId, Is.EqualTo("client-1"));
        Assert.That(state.Waiting!.LastTestPassed, Is.Null, "an answer without the state of a started test writes no result");
    }

    [Test]
    public async Task AWrongNonce_ChangesNothing()
    {
        await using var host = await CompanySignInTestHost.StartAsync();
        await host.SetUpWorkingAsync();
        await host.SaveAsync(clientId: "client-2");
        host.Provider.NonceOverride = "not-the-nonce";
        await AssertFailedAndUnchanged(host);
    }

    [Test]
    public async Task TheTestSignInLinksAndSignsInNobody()
    {
        await using var host = await CompanySignInTestHost.StartAsync();
        await host.SetUpWorkingAsync();
        await host.SaveAsync(clientId: "client-2");
        var (_, last) = await host.RunTestSignInAsync();
        var cookies = last.Headers.TryGetValues("Set-Cookie", out var values) ? values : [];
        Assert.That(cookies, Has.All.Contain("expires=Thu, 01 Jan 1970"), "only the one-time sign-in cookies may be cleared; no session is set");
        Assert.That(await host.OpenDatabase().Set<Automaton.Api.Entities.UserCompanyLink>().CountAsync(), Is.Zero);
    }

    [Test]
    public async Task Require_NeedsAWorkingSettingAndASystemAdministratorWithAPassword()
    {
        await using var host = await CompanySignInTestHost.StartAsync();
        var body = new CompanySignInRequireRequest(true);
        Assert.That((await host.SendAsync(HttpMethod.Put, Route + "/require", body: body)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await host.SendAsync(HttpMethod.Put, Route + "/require", body: new CompanySignInRequireRequest(false))).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task TurnOff_RemovesTheSettings()
    {
        await using var host = await CompanySignInTestHost.StartAsync();
        await host.SetUpWorkingAsync();
        Assert.That((await host.SendAsync(HttpMethod.Delete, Route)).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((await State(host)).Working, Is.Null);
    }

    private static async Task AssertFailedAndUnchanged(CompanySignInTestHost host)
    {
        var (location, _) = await host.RunTestSignInAsync();
        Assert.That(location, Does.Contain("test=failed"));
        var state = await State(host);
        Assert.That(state.Working!.ClientId, Is.EqualTo("client-1"));
        Assert.That(state.Waiting!.LastTestPassed, Is.False);
        Assert.That(state.Waiting.LastTestError, Is.Not.Empty);
    }

    private static async Task<CompanySignInState> State(CompanySignInTestHost host) =>
        (await (await host.SendAsync(HttpMethod.Get, Route)).Content.ReadFromJsonAsync<CompanySignInState>())!;
}
