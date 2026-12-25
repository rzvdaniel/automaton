using System.Net;
using System.Net.Http.Json;
using Automaton.Api.Models;
using Automaton.Api.Services.CompanySignIn;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class CompanySignInAddressTests
{
    private const string Api = "api.example.test";
    private const string Studio = "http://studio.example.test";

    private static Uri OnApi(string pathAndQuery) => new($"http://{Api}{pathAndQuery}");

    private static async Task<CompanySignInTestHost> StartAsync(string website = Studio)
    {
        var host = await CompanySignInTestHost.StartAsync(websiteUrl: website);
        await host.SetUpWorkingAsync();
        return host;
    }

    private static async Task<HttpResponseMessage> BrowseToProviderAndBackAsync(CompanySignInTestHost host, BrowserCookieJar browser, HttpResponseMessage challenge, Action<HttpRequestMessage>? configure = null, string address = Api)
    {
        Assert.That(challenge.StatusCode, Is.EqualTo(HttpStatusCode.Redirect), "start must send the browser to the provider");
        var atProvider = await host.Provider.Client.GetAsync(challenge.Headers.Location!);
        return await browser.SendAsync(HttpMethod.Get, new Uri($"http://{address}{atProvider.Headers.Location!.PathAndQuery}"), configure);
    }

    [Test]
    public async Task SignIn_OnTwoHostNames_EndsOnStudioWithASession()
    {
        await using var host = await StartAsync();
        await CompanySignInTests.AddUser(host, invited: true);
        var browser = new BrowserCookieJar(host.Client);

        var challenge = await browser.SendAsync(HttpMethod.Get, OnApi(CompanySignInPaths.Start));
        var callback = await BrowseToProviderAndBackAsync(host, browser, challenge);

        Assert.That(callback.Headers.Location!.OriginalString, Is.EqualTo(Studio + "/signin?company=ticket"));
        Assert.That(browser.Holds("studio.example.test", CompanySignInPaths.TicketCookie), Is.False);
        Assert.That(browser.Holds(Api, CompanySignInPaths.TicketCookie), Is.True);
        var exchange = await browser.SendAsync(HttpMethod.Post, OnApi(CompanySignInPaths.Exchange));
        Assert.That(exchange.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await exchange.Content.ReadAsStringAsync(), Does.Contain("signedIn").IgnoreCase);
    }

    [Test]
    public async Task Linking_OnTwoHostNames_EndsOnTheStudioAccountPage()
    {
        await using var host = await StartAsync();
        var (user, session, _) = await CompanySignInTests.AddSignedInAdministrator(host);
        var browser = new BrowserCookieJar(host.Client);

        var started = await browser.SendAsync(HttpMethod.Post, OnApi(CompanySignInPaths.LinkRequest), request =>
        {
            CompanySignInTestHost.AddIdentity(request, user, session);
            request.Headers.Add("X-Test-Role", "SysAdmin");
            request.Content = JsonContent.Create(new CompanyLinkRequest(null));
        });
        var startUrl = (await started.Content.ReadFromJsonAsync<CompanyLinkStart>())!.StartUrl;
        var challenge = await browser.SendAsync(HttpMethod.Get, OnApi(startUrl));
        var callback = await BrowseToProviderAndBackAsync(host, browser, challenge);

        Assert.That(callback.Headers.Location!.OriginalString, Is.EqualTo(Studio + "/account?company=linked"));
        Assert.That(await host.OpenDatabase().UserCompanyLinks.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task TheSettingsTest_OnTwoHostNames_EndsOnTheStudioSettingsPage()
    {
        await using var host = await CompanySignInTestHost.StartAsync(websiteUrl: Studio);
        var browser = new BrowserCookieJar(host.Client);
        Assert.That((await host.SaveAsync()).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var started = await browser.SendAsync(HttpMethod.Post, OnApi("/" + CompanySignInPaths.AdminRoute + "/test"), request => request.Headers.Add("X-Test-Role", "SysAdmin"));
        var startUrl = (await started.Content.ReadFromJsonAsync<CompanySignInTestStart>())!.StartUrl;
        var challenge = await browser.SendAsync(HttpMethod.Get, OnApi(startUrl));
        var callback = await BrowseToProviderAndBackAsync(host, browser, challenge);

        Assert.That(callback.Headers.Location!.OriginalString, Is.EqualTo(Studio + "/settings/company-sign-in?test=passed"));
    }

    [Test]
    public async Task OneSharedAddress_KeepsWorking()
    {
        await using var host = await StartAsync("http://localhost");
        await CompanySignInTests.AddUser(host, invited: true);
        var browser = new BrowserCookieJar(host.Client);

        var challenge = await browser.SendAsync(HttpMethod.Get, new Uri("http://localhost" + CompanySignInPaths.Start));
        var callback = await BrowseToProviderAndBackAsync(host, browser, challenge, address: "localhost");
        var exchange = await browser.SendAsync(HttpMethod.Post, new Uri("http://localhost" + CompanySignInPaths.Exchange));

        Assert.That(callback.Headers.Location!.OriginalString, Is.EqualTo("http://localhost/signin?company=ticket"));
        Assert.That(exchange.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task AForgedHostHeader_DoesNotChangeWhereThePersonIsSent()
    {
        await using var host = await StartAsync();
        await CompanySignInTests.AddUser(host, invited: true);
        var browser = new BrowserCookieJar(host.Client);

        var challenge = await browser.SendAsync(HttpMethod.Get, OnApi(CompanySignInPaths.Start), request => request.Headers.Host = "evil.example.test");
        var callback = await BrowseToProviderAndBackAsync(host, browser, challenge, request => request.Headers.Host = "evil.example.test");

        Assert.That(callback.Headers.Location!.OriginalString, Is.EqualTo(Studio + "/signin?company=ticket"));
    }

    [Test]
    public async Task TheSettingsAnswer_NamesTheRedirectUrlsOnTheApiAddress()
    {
        await using var host = await StartAsync();
        var browser = new BrowserCookieJar(host.Client);

        var response = await browser.SendAsync(HttpMethod.Get, OnApi("/" + CompanySignInPaths.AdminRoute), r => r.Headers.Add("X-Test-Role", "SysAdmin"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var state = await response.Content.ReadFromJsonAsync<CompanySignInState>();

        Assert.That(state!.SignInRedirectUrl, Is.EqualTo($"http://{Api}/api/Account/company/callback"));
        Assert.That(state.TestRedirectUrl, Is.EqualTo($"http://{Api}/api/Account/company/test/callback"));
    }

    [Test]
    public async Task AProviderThatCannotBeReached_SendsThePersonToTheUnavailableMessage()
    {
        await using var host = await StartAsync();
        host.Provider.Down = true;
        var browser = new BrowserCookieJar(host.Client);

        var start = await browser.SendAsync(HttpMethod.Get, OnApi(CompanySignInPaths.Start));

        Assert.That(start.Headers.Location!.OriginalString, Is.EqualTo(Studio + "/signin?company=unavailable"));
        Assert.That(host.Audit, Has.Some.Contain("provider-not-reachable"));
    }

    [Test]
    public async Task AProviderThatFailsWhileAnsweringTheCallback_SendsThePersonToTheUnavailableMessage()
    {
        await using var host = await StartAsync();
        await CompanySignInTests.AddUser(host, invited: true);
        var browser = new BrowserCookieJar(host.Client);
        var challenge = await browser.SendAsync(HttpMethod.Get, OnApi(CompanySignInPaths.Start));
        host.Provider.TokenDown = true;

        var callback = await BrowseToProviderAndBackAsync(host, browser, challenge);

        Assert.That(callback.Headers.Location!.OriginalString, Is.EqualTo(Studio + "/signin?company=unavailable"));
        Assert.That(host.Audit, Has.Some.Contain("provider-not-reachable"));
    }

    [Test]
    public void ACancelledRequest_IsNotProviderDown()
    {
        Assert.That(CompanyStudioAddress.ProviderUnreachable(new TaskCanceledException()), Is.False);
        Assert.That(CompanyStudioAddress.ProviderUnreachable(new TaskCanceledException("t", new TimeoutException())), Is.True);
        Assert.That(CompanyStudioAddress.ProviderUnreachable(new HttpRequestException()), Is.True);
    }
}
