using Automaton.Api.Services.CompanySignIn;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class CompanyRedirectPromptTests
{
    private static async Task<OpenIdConnectMessage> Redirect(OpenIdConnectEvents events, params (string Key, string Value)[] items)
    {
        var properties = new AuthenticationProperties();
        foreach (var (key, value) in items) properties.Items[key] = value;
        var context = new RedirectContext(new DefaultHttpContext(), new AuthenticationScheme("oidc", null, typeof(OpenIdConnectHandler)), new OpenIdConnectOptions(), properties)
        {
            ProtocolMessage = new OpenIdConnectMessage()
        };
        await events.RedirectToIdentityProvider(context);
        return context.ProtocolMessage;
    }

        [TestCase("Google", "example.com")]
    [TestCase("Microsoft", "")]
    public async Task SignIn_AsksForTheAccountList(string provider, string domain)
    {
        var message = await Redirect(new CompanyLoginEvents(), (CompanyLoginEvents.FlowItem, CompanyLoginEvents.SignInFlow), (CompanyLoginEvents.DomainItem, domain));
        Assert.That(message.Prompt, Is.EqualTo("select_account"));
        Assert.That(message.GetParameter("hd"), Is.EqualTo(provider == "Google" ? "example.com" : null));
    }

        [TestCase("example.com")]
    [TestCase("")]
    public async Task Link_AsksForTheAccountList(string domain)
    {
        var message = await Redirect(new CompanyLoginEvents(), (CompanyLoginEvents.FlowItem, CompanyLoginEvents.LinkFlow), (CompanyLoginEvents.DomainItem, domain));
        Assert.That(message.Prompt, Is.EqualTo("select_account"));
    }

        [TestCase("example.com")]
    [TestCase("")]
    public async Task SettingsTest_AsksForTheAccountList(string domain)
    {
        var message = await Redirect(new CompanyTestEvents(), ("hd", domain));
        Assert.That(message.Prompt, Is.EqualTo("select_account"));
    }

    [Test]
    public async Task ConsentTrip_SendsConsentAlone()
    {
        var message = await Redirect(new CompanyLoginEvents(), (CompanyLoginEvents.FlowItem, CompanyLoginEvents.SignInFlow), (CompanyLoginEvents.ConsentItem, "true"));
        Assert.That(message.Prompt, Is.EqualTo("consent"));
    }
}
