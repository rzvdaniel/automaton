using System.Net;
using System.Net.Http.Json;
using Automaton.Api.Authentication;
using Automaton.Api.Constants;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Models;
using Automaton.Api.Services.CompanySignIn;
using Automaton.Identity.TwoFactor;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class CompanySignInTests
{
    internal const string Address = "person@example.test";
    internal const string Password = "Correct-Horse-9";

    [Test]
    public async Task WithoutThePreviewValue_TheNewAddressesAnswer404()
    {
        await using var host = await CompanySignInTestHost.StartAsync(preview: false);
        foreach (var (method, url) in new[]
        {
            (HttpMethod.Get, CompanySignInPaths.Start), (HttpMethod.Post, CompanySignInPaths.LinkRequest),
            (HttpMethod.Get, CompanySignInPaths.LinkStart), (HttpMethod.Post, CompanySignInPaths.Exchange),
            (HttpMethod.Get, CompanySignInPaths.Callback + "?code=x&state=y")
        })
            Assert.That((await host.SendAsync(method, url)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), url);
    }

    [Test]
    public async Task AnInvitedPerson_IsSignedInAndLinked()
    {
        await using var host = await StartWorkingAsync();
        var user = await AddUser(host, invited: true);

        var callback = await host.RunSignInAsync();
        var signedIn = await host.ExchangeAsync(callback);

        Assert.That(callback.Headers.Location!.OriginalString, Does.Contain("company=ticket"));
        Assert.That(signedIn.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await signedIn.Content.ReadAsStringAsync(), Does.Contain("signedIn").IgnoreCase);
        await using var db = host.OpenDatabase();
        Assert.That((await db.UserCompanyLinks.SingleAsync()).UserId, Is.EqualTo(user));
        Assert.That((await db.Users.SingleAsync(u => u.Id == user)).EmailConfirmed, Is.True);
        Assert.That((await db.RefreshTokens.SingleAsync()).SignInOrigin, Is.EqualTo(SignInOrigin.Company));
    }

    [Test]
    public async Task AnExistingPerson_IsLinkedAndTheirPasswordSessionsEnd()
    {
        await using var host = await StartWorkingAsync();
        var user = await AddUser(host, confirmed: true, password: true);
        var password = new RefreshToken(user, SignInOrigin.Password);
        await using (var db = host.OpenDatabase())
        {
            db.RefreshTokens.Add(password);
            await db.SaveChangesAsync();
        }

        var callback = await host.RunSignInAsync();

        Assert.That(callback.Headers.Location!.OriginalString, Does.Contain("company=ticket"));
        await using var check = host.OpenDatabase();
        Assert.That((await check.RefreshTokens.SingleAsync(t => t.Id == password.Id)).Revoked, Is.True);
    }

    [Test]
    public async Task AnUnknownPerson_GetsTheGeneralRefusalAndNothingIsWritten()
    {
        await using var host = await StartWorkingAsync();
        await AddUser(host, email: "someone-else@example.test", invited: true);

        var callback = await host.RunSignInAsync();

        AssertRefused(callback);
        Assert.That(host.Audit, Has.Some.Contain("unknown-person"));
        Assert.That(await host.OpenDatabase().UserCompanyLinks.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task AnotherTenant_IsRefused()
    {
        await using var host = await StartWorkingAsync();
        await AddUser(host, invited: true);
        host.Provider.TenantClaim = "some-other-tenant";

        AssertRefused(await host.RunSignInAsync());
        Assert.That(host.Audit, Has.Some.Contain("other-tenant"));
    }

    [Test]
    public async Task AGuest_IsRefused()
    {
        await using var host = await StartWorkingAsync();
        await AddUser(host, invited: true);
        host.Provider.Account = "1";

        AssertRefused(await host.RunSignInAsync());
        Assert.That(host.Audit, Has.Some.Contain("guest"));
    }

    [TestCase(null)]
    [TestCase("false")]
    public async Task AnUnverifiedAddress_IsNeverLinkedByEmail(string? verified)
    {
        await using var host = await StartWorkingAsync();
        await AddUser(host, invited: true);
        host.Provider.EmailVerified = verified;

        AssertRefused(await host.RunSignInAsync());
        Assert.That(host.Audit, Has.Some.Contain("unverified-address"));
        Assert.That(await host.OpenDatabase().UserCompanyLinks.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task ADisabledAccount_IsRefused()
    {
        await using var host = await StartWorkingAsync();
        await AddUser(host, invited: true, disabled: true);

        AssertRefused(await host.RunSignInAsync());
        Assert.That(host.Audit, Has.Some.Contain("disabled-account"));
    }

    [TestCase("state")]
    [TestCase("nonce")]
    public async Task AWrongStateOrNonce_IsRefusedAndLinksNobody(string which)
    {
        await using var host = await StartWorkingAsync();
        await AddUser(host, invited: true);
        if (which == "state") host.Provider.StateOverride = "not-the-state";
        else host.Provider.NonceOverride = "not-the-nonce";

        AssertRefused(await host.RunSignInAsync());
        Assert.That(await host.OpenDatabase().UserCompanyLinks.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task AnAddressReassignedAfterLinking_DoesNotMoveTheAccount()
    {
        await using var host = await StartWorkingAsync();
        var user = await AddUser(host, invited: true);
        Assert.That((await host.RunSignInAsync()).Headers.Location!.OriginalString, Does.Contain("company=ticket"));

        await using (var db = host.OpenDatabase())
            await db.Users.Where(u => u.Id == user).ExecuteUpdateAsync(s => s.SetProperty(u => u.NormalizedEmail, "RENAMED@EXAMPLE.TEST"));
        Assert.That((await host.RunSignInAsync()).Headers.Location!.OriginalString, Does.Contain("company=ticket"), "the stored identity still signs in");

        host.Provider.Oid = "object-of-someone-else";
        await using (var db = host.OpenDatabase())
            await db.Users.Where(u => u.Id == user).ExecuteUpdateAsync(s => s.SetProperty(u => u.NormalizedEmail, Address.ToUpperInvariant()));
        AssertRefused(await host.RunSignInAsync());
        Assert.That(host.Audit, Has.Some.Contain("already-linked-to-another-identity"));
    }

    [Test]
    public async Task ASecondLinkAttempt_IsRefused()
    {
        await using var host = await StartWorkingAsync();
        await AddUser(host, invited: true);
        await host.RunSignInAsync();
        host.Provider.Oid = "second-identity";

        AssertRefused(await host.RunSignInAsync());
        Assert.That(await host.OpenDatabase().UserCompanyLinks.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task ASystemAdministrator_IsNeverLinkedByEmail()
    {
        await using var host = await StartWorkingAsync();
        await AddUser(host, confirmed: true, password: true, administrator: true);

        AssertRefused(await host.RunSignInAsync());
        Assert.That(host.Audit, Has.Some.Contain("system-administrator-not-linked-by-email"));
        Assert.That(await host.OpenDatabase().UserCompanyLinks.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task ASystemAdministrator_LinksFromTheAccountPageAndKeepsPasswordSessions()
    {
        await using var host = await StartWorkingAsync();
        var (user, session, password) = await AddSignedInAdministrator(host);

        var started = await host.SendAsync(HttpMethod.Post, CompanySignInPaths.LinkRequest, "SysAdmin", new CompanyLinkRequest(null), user, session);
        Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var url = (await started.Content.ReadFromJsonAsync<CompanyLinkStart>())!.StartUrl;
        var callback = await host.RunSignInAsync(url, cookie: CompanySignInTestHost.LinkBindingOf(started));

        Assert.That(callback.Headers.Location!.OriginalString, Does.Contain("company=linked"));
        await using var db = host.OpenDatabase();
        Assert.That((await db.UserCompanyLinks.SingleAsync()).UserId, Is.EqualTo(user));
        Assert.That((await db.RefreshTokens.SingleAsync(t => t.Id == password)).Revoked, Is.False);
    }

    [Test]
    public async Task ALinkStartUrlOpenedInAnotherBrowser_IsNotStarted()
    {
        await using var host = await StartWorkingAsync();
        var (user, session, _) = await AddSignedInAdministrator(host);
        var started = await host.SendAsync(HttpMethod.Post, CompanySignInPaths.LinkRequest, "SysAdmin", new CompanyLinkRequest(null), user, session);
        var url = (await started.Content.ReadFromJsonAsync<CompanyLinkStart>())!.StartUrl;

        Assert.That((await host.SendAsync(HttpMethod.Get, url, null)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        var other = host.Request(HttpMethod.Get, url, null);
        other.Headers.Add("Cookie", CompanySignInPaths.LinkBindingCookie + "=other");
        var wrong = await host.Client.SendAsync(other);
        Assert.That(wrong.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task ALinkRequestFinishedAfterItsSessionEnded_ChangesNothing()
    {
        await using var host = await StartWorkingAsync();
        var (user, session, _) = await AddSignedInAdministrator(host);
        var started = await host.SendAsync(HttpMethod.Post, CompanySignInPaths.LinkRequest, "SysAdmin", new CompanyLinkRequest(null), user, session);
        var url = (await started.Content.ReadFromJsonAsync<CompanyLinkStart>())!.StartUrl;
        var onStart = host.Request(HttpMethod.Get, url, null);
        onStart.Headers.Add("Cookie", CompanySignInTestHost.LinkBindingOf(started)!);
        var challenge = await host.Client.SendAsync(onStart);
        Assert.That(challenge.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
        await using (var db = host.OpenDatabase())
            await db.RefreshTokens.ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, DateTime.UtcNow));

        var callback = await FinishAsync(host, challenge);

        Assert.That(callback.Headers.Location!.OriginalString, Does.Contain("company=refused"));
        Assert.That(await host.OpenDatabase().UserCompanyLinks.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task ALinkRequestOfAnotherUsersSession_IsNotStarted()
    {
        await using var host = await StartWorkingAsync();
        var (user, _, _) = await AddSignedInAdministrator(host);
        var other = await AddUser(host, email: "other@example.test", confirmed: true);
        var otherSession = new RefreshToken(other, SignInOrigin.Password);
        await using (var db = host.OpenDatabase())
        {
            db.RefreshTokens.Add(otherSession);
            await db.SaveChangesAsync();
        }

        var started = await host.SendAsync(HttpMethod.Post, CompanySignInPaths.LinkRequest, "SysAdmin", new CompanyLinkRequest(null), user, otherSession.SessionId);
        var url = (await started.Content.ReadFromJsonAsync<CompanyLinkStart>())!.StartUrl;

        Assert.That((await host.SendAsync(HttpMethod.Get, url, null)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task APersonWithTwoFactor_GetsAChallengeAfterCompanySignIn()
    {
        await using var host = await StartWorkingAsync();
        var user = await AddUser(host, invited: true);
        await using (var db = host.OpenDatabase())
        {
            db.UserTwoFactors.Add(new UserTwoFactor { UserId = user, State = UserTwoFactorState.Enabled, ProtectedSecret = "secret" });
            await db.SaveChangesAsync();
        }

        var answer = await host.ExchangeAsync(await host.RunSignInAsync());

        Assert.That(await answer.Content.ReadAsStringAsync(), Does.Contain("challenge").IgnoreCase);
        await using var check = host.OpenDatabase();
        Assert.That(await check.RefreshTokens.CountAsync(), Is.Zero, "no session before the code");
        Assert.That((await check.LoginChallenges.SingleAsync(c => c.Purpose == LoginChallenges.SignInPurpose)).SignInOrigin, Is.EqualTo(SignInOrigin.Company));
    }

    [Test]
    public async Task ATicket_WorksOnce()
    {
        await using var host = await StartWorkingAsync();
        await AddUser(host, invited: true);
        var callback = await host.RunSignInAsync();
        var cookie = CompanySignInTestHost.TicketCookieOf(callback);

        Assert.That((await host.ExchangeAsync(callback, cookie)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await host.ExchangeAsync(callback, cookie)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await host.ExchangeAsync(callback, "")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task ATicket_IsNoTwoFactorChallengeToken()
    {
        await using var host = await StartWorkingAsync();
        var user = await AddUser(host, invited: true);
        var callback = await host.RunSignInAsync();
        var ticket = Uri.UnescapeDataString(CompanySignInTestHost.TicketCookieOf(callback)!.Split('=', 2)[1]);
        await using var db = host.OpenDatabase();
        var challenges = new LoginChallenges(db, TimeProvider.System, new TwoFactorOptions());

        Assert.That(user, Is.Not.EqualTo(Guid.Empty));
        Assert.That(await challenges.FindOpenAsync(ticket, default), Is.Null);
    }

    [Test]
    public async Task AnAnonymousCallbackWithAForgedState_LeavesTheLastTestResultUnchanged()
    {
        await using var host = await CompanySignInTestHost.StartAsync();
        await host.SetUpWorkingAsync();
        await host.SaveAsync(clientId: "client-2");
        host.Provider.NonceOverride = "not-the-nonce";
        await host.RunTestSignInAsync();
        var before = await host.OpenDatabase().CompanySignInSettings.AsNoTracking().SingleAsync(x => !x.IsWorking);
        Assert.That(before.LastTestPassed, Is.False);

        var forged = await host.Client.GetAsync(CompanySignInPaths.TestCallback + "?code=x&state=forged");
        host.Provider.NonceOverride = null;
        var forgedLogin = await host.Client.GetAsync(CompanySignInPaths.Callback + "?code=x&state=forged");

        Assert.That(forged.StatusCode, Is.AnyOf(HttpStatusCode.Redirect, HttpStatusCode.BadRequest));
        Assert.That(forgedLogin.StatusCode, Is.AnyOf(HttpStatusCode.Redirect, HttpStatusCode.BadRequest));
        var after = await host.OpenDatabase().CompanySignInSettings.AsNoTracking().SingleAsync(x => !x.IsWorking);
        Assert.That(after.LastTestAt, Is.EqualTo(before.LastTestAt));
        Assert.That(after.LastTestError, Is.EqualTo(before.LastTestError));
        Assert.That(after.LastTestPassed, Is.EqualTo(before.LastTestPassed));
    }

    [Test]
    public async Task TheProviderOptions_AreClearedWhenSettingsChange_NotOnEveryRequest()
    {
        await using var host = await StartWorkingAsync();
        var monitor = host.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>();
        var first = monitor.Get(CompanySignInPaths.LoginScheme);
        await host.SendAsync(HttpMethod.Get, CompanySignInPaths.Start, null);
        await host.SendAsync(HttpMethod.Get, CompanySignInPaths.Start, null);
        Assert.That(monitor.Get(CompanySignInPaths.LoginScheme), Is.SameAs(first));

        await host.SaveAsync(clientId: "client-2");
        await host.RunTestSignInAsync();
        Assert.That(monitor.Get(CompanySignInPaths.LoginScheme), Is.Not.SameAs(first));
        Assert.That(monitor.Get(CompanySignInPaths.LoginScheme).ClientId, Is.EqualTo("client-2"));
    }

    [Test]
    public async Task StartingWithoutWorkingSettings_Answers404()
    {
        await using var host = await CompanySignInTestHost.StartAsync();
        Assert.That((await host.SendAsync(HttpMethod.Get, CompanySignInPaths.Start, null)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    internal static async Task<CompanySignInTestHost> StartWorkingAsync()
    {
        var host = await CompanySignInTestHost.StartAsync();
        await host.SetUpWorkingAsync();
        return host;
    }

    private static void AssertRefused(HttpResponseMessage callback)
    {
        Assert.That(callback.Headers.Location!.OriginalString, Does.Contain("company=refused"));
        Assert.That(CompanySignInTestHost.TicketCookieOf(callback), Is.Null);
    }

    private static async Task<HttpResponseMessage> FinishAsync(CompanySignInTestHost host, HttpResponseMessage challenge)
    {
        var cookies = string.Join("; ", challenge.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));
        var atProvider = await host.Provider.Client.GetAsync(challenge.Headers.Location!);
        var callback = new HttpRequestMessage(HttpMethod.Get, atProvider.Headers.Location!.PathAndQuery);
        callback.Headers.Add("Cookie", cookies);
        return await host.Client.SendAsync(callback);
    }

    internal static async Task<(Guid User, Guid Session, Guid Password)> AddSignedInAdministrator(CompanySignInTestHost host)
    {
        var user = await AddUser(host, confirmed: true, password: true, administrator: true);
        var token = new RefreshToken(user, SignInOrigin.Password);
        await using var db = host.OpenDatabase();
        db.RefreshTokens.Add(token);
        await db.SaveChangesAsync();
        return (user, token.SessionId!.Value, token.Id);
    }

    internal static async Task<Guid> AddUser(
        CompanySignInTestHost host, string email = Address, bool invited = false, bool confirmed = false,
        bool password = false, bool disabled = false, bool administrator = false)
    {
        var id = Guid.NewGuid();
        await using var db = host.OpenDatabase();
        db.Users.Add(new ApplicationUser
        {
            Id = id,
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            PublicUsername = "user" + id.ToString("N")[..8],
            EmailConfirmed = confirmed,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            RegistrationProvider = invited ? RegistrationProviders.Invitation : RegistrationProviders.Password,
            PasswordHash = password ? new Microsoft.AspNetCore.Identity.PasswordHasher<ApplicationUser>().HashPassword(null!, Password) : null,
            LockoutEnd = disabled ? DateTimeOffset.UtcNow.AddYears(100) : null
        });
        if (administrator)
        {
            var role = new ApplicationRole { Id = Guid.NewGuid(), Name = UserRole.SystemAdministrator, NormalizedName = UserRole.SystemAdministrator.ToUpperInvariant() };
            db.Roles.Add(role);
            db.UserRoles.Add(new ApplicationUserRole { UserId = id, RoleId = role.Id });
        }
        await db.SaveChangesAsync();
        return id;
    }
}
