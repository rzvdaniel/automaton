using Automaton.Identity.CompanySignIn;
using NUnit.Framework;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class CompanyClaimsValidatorTests
{
    private static readonly CompanyServerSettings Entra = new(CompanyProvider.Microsoft, "tenant-1");
    private static readonly CompanyServerSettings Workspace = new(CompanyProvider.Google, "example.com");

    private static Dictionary<string, string> EntraClaims() => new()
    {
        ["tid"] = "tenant-1", ["oid"] = "oid-1", ["acct"] = "0", ["xms_edov"] = "true", ["email"] = "a@example.com"
    };

    private static Dictionary<string, string> GoogleClaims() => new()
    {
        ["sub"] = "sub-1", ["hd"] = "example.com", ["email_verified"] = "true", ["email"] = "a@example.com"
    };

    [Test]
    public void Entra_Member_IsAcceptedWithTenantScopedId()
    {
        var result = CompanyClaimsValidator.Validate(Entra, EntraClaims());
        Assert.That(result.Accepted);
        Assert.That(result.Identity!.ProviderUserId, Is.EqualTo("tenant-1:oid-1"));
        Assert.That(result.Identity.Email, Is.EqualTo("a@example.com"));
    }

    [Test]
    public void Entra_OtherTenant_IsRefused()
    {
        var claims = EntraClaims();
        claims["tid"] = "tenant-2";
        Assert.That(CompanyClaimsValidator.Validate(Entra, claims).Refusal, Is.EqualTo(CompanyRefusal.OtherTenant));
    }

    [TestCase("1")]
    [TestCase(null)]
    public void Entra_Guest_IsRefused(string? acct)
    {
        var claims = EntraClaims();
        if (acct is null) claims.Remove("acct"); else claims["acct"] = acct;
        Assert.That(CompanyClaimsValidator.Validate(Entra, claims).Refusal, Is.EqualTo(CompanyRefusal.Guest));
    }

    [TestCase("false")]
    [TestCase(null)]
    public void Entra_UnverifiedAddress_GivesNoEmailToLinkBy(string? edov)
    {
        var claims = EntraClaims();
        if (edov is null) claims.Remove("xms_edov"); else claims["xms_edov"] = edov;
        Assert.That(CompanyClaimsValidator.Validate(Entra, claims).Identity!.Email, Is.Null);
    }

    [Test]
    public void Google_Member_IsAccepted()
    {
        var result = CompanyClaimsValidator.Validate(Workspace, GoogleClaims());
        Assert.That(result.Identity!.ProviderUserId, Is.EqualTo("sub-1"));
        Assert.That(result.Identity.Email, Is.EqualTo("a@example.com"));
    }

    [Test]
    public void Google_OtherDomainOrNoHostedDomain_IsRefused()
    {
        var other = GoogleClaims();
        other["hd"] = "other.com";
        var none = GoogleClaims();
        none.Remove("hd");
        Assert.That(CompanyClaimsValidator.Validate(Workspace, other).Refusal, Is.EqualTo(CompanyRefusal.OtherTenant));
        Assert.That(CompanyClaimsValidator.Validate(Workspace, none).Refusal, Is.EqualTo(CompanyRefusal.OtherTenant));
    }

    [Test]
    public void Google_EmailSuffixIsNotTheDomainCheck()
    {
        var claims = GoogleClaims();
        claims["hd"] = "other.com";
        claims["email"] = "a@example.com";
        Assert.That(CompanyClaimsValidator.Validate(Workspace, claims).Accepted, Is.False);
    }

    [Test]
    public void Google_UnverifiedEmail_GivesNoEmailToLinkBy()
    {
        var claims = GoogleClaims();
        claims["email_verified"] = "false";
        Assert.That(CompanyClaimsValidator.Validate(Workspace, claims).Identity!.Email, Is.Null);
    }

    [Test]
    public void MissingStableId_IsRefused()
    {
        var claims = GoogleClaims();
        claims.Remove("sub");
        Assert.That(CompanyClaimsValidator.Validate(Workspace, claims).Refusal, Is.EqualTo(CompanyRefusal.MissingIdentity));
    }
}
