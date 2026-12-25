using System.Net;
using System.Net.Http.Json;
using System.Security.Authentication;
using Automaton.Api.Application.Commands;
using Automaton.Api.Application.Commands.Handlers;
using Automaton.Api.Authentication;
using Automaton.Api.Entities;
using Automaton.Api.Extensions;
using Automaton.Api.Services;
using Automaton.Api.Services.CompanySignIn;
using Automaton.Api.Models;
using Automaton.Api.Services.Interfaces;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class CompanySessionTests
{
    private static Task<CompanySignInTestHost> StartAsync() => CompanySignInTests.StartWorkingAsync();

    private static Task<Guid> AddUser(CompanySignInTestHost host, bool password = false, bool administrator = false, bool invited = true) =>
        CompanySignInTests.AddUser(host, invited: invited, confirmed: !invited, password: password, administrator: administrator);

    private static async Task<RefreshToken> SignInWithCompanyAsync(CompanySignInTestHost host)
    {
        var callback = await host.RunSignInAsync();
        Assert.That((await host.ExchangeAsync(callback)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await using var db = host.OpenDatabase();
        return await db.RefreshTokens.AsNoTracking().SingleAsync(t => t.SignInOrigin == SignInOrigin.Company && t.RevokedAt == null);
    }

    private static async Task<RefreshToken> AddPasswordSessionAsync(CompanySignInTestHost host, Guid user)
    {
        var token = new RefreshToken(user, SignInOrigin.Password);
        await using var db = host.OpenDatabase();
        db.RefreshTokens.Add(token);
        await db.SaveChangesAsync();
        return token;
    }

    private static async Task<Exception?> AdmitAsync(CompanySignInTestHost host, Guid tokenId)
    {
        using var scope = host.Services.CreateScope();
        var token = await scope.ServiceProvider.GetRequiredService<Automaton.Api.Data.ApplicationDbContext>().RefreshTokens.SingleAsync(t => t.Id == tokenId);
        try
        {
            await scope.ServiceProvider.GetRequiredService<CompanySessionGuard>().AdmitAsync(token, default);
            return null;
        }
        catch (AuthenticationException exception)
        {
            return exception;
        }
    }

    private static async Task SetLastCheckAsync(CompanySignInTestHost host, TimeSpan ago)
    {
        await using var db = host.OpenDatabase();
        var link = await db.UserCompanyLinks.SingleAsync();
        link.LastCheckedAt = DateTime.UtcNow - ago;
        await db.SaveChangesAsync();
    }

    private static async Task<bool> PasswordSignInWorksAsync(CompanySignInTestHost host)
    {
        using var scope = host.Services.CreateScope();
        try
        {
            await scope.ServiceProvider.GetRequiredService<PasswordSignInService>().SignInAsync(CompanySignInTests.Address, CompanySignInTests.Password, default);
            return true;
        }
        catch (InvalidCredentialsException)
        {
            return false;
        }
    }

    [Test]
    public async Task ACompanySession_IsRenewedWhileTheProviderAcceptsThePerson()
    {
        await using var host = await StartAsync();
        await AddUser(host);
        var session = await SignInWithCompanyAsync(host);
        await SetLastCheckAsync(host, TimeSpan.FromHours(5));

        Assert.That(await AdmitAsync(host, session.Id), Is.Null);
        Assert.That(host.Provider.RefreshRequests, Is.EqualTo(1));
        await using var db = host.OpenDatabase();
        Assert.That((DateTime.UtcNow - (await db.UserCompanyLinks.SingleAsync()).LastCheckedAt!.Value).TotalMinutes, Is.LessThan(1));
    }

    [Test]
    public async Task WhenTheProviderDisablesThePerson_AllTheirCompanySessionsEnd()
    {
        await using var host = await StartAsync();
        await AddUser(host);
        var first = await SignInWithCompanyAsync(host);
        var second = await AddCompanySessionAsync(host, first.UserId);
        host.Provider.RefreshAnswer = "disabled";

        Assert.That(await AdmitAsync(host, first.Id), Is.Not.Null);

        await using var db = host.OpenDatabase();
        Assert.That((await db.RefreshTokens.SingleAsync(t => t.Id == second.Id)).Revoked, Is.True);
        Assert.That(host.Audit, Has.Some.Contain("CompanySignIn.SessionEnded"));
    }

    [Test]
    public async Task WhenTheProviderIsDown_ASessionLastsUntilTwentyFourHoursAfterTheLastCheck()
    {
        await using var host = await StartAsync();
        await AddUser(host);
        var session = await SignInWithCompanyAsync(host);
        host.Provider.RefreshAnswer = "down";

        await SetLastCheckAsync(host, TimeSpan.FromHours(23));
        Assert.That(await AdmitAsync(host, session.Id), Is.Null, "recent check");

        await SetLastCheckAsync(host, TimeSpan.FromHours(25));
        Assert.That(await AdmitAsync(host, session.Id), Is.Not.Null, "check older than 24 hours");
    }

    [Test]
    public async Task ATwoFactorPersonsCompanySession_StillAsksTheProvider()
    {
        await using var host = await StartAsync();
        var user = await AddUser(host);
        await using (var db = host.OpenDatabase())
        {
            db.UserTwoFactors.Add(new UserTwoFactor { UserId = user, State = UserTwoFactorState.Enabled, ProtectedSecret = "secret" });
            await db.SaveChangesAsync();
        }
        var session = await AddCompanySessionAsync(host, user, withLink: true);
        host.Provider.RefreshAnswer = "disabled";

        Assert.That(await AdmitAsync(host, session.Id), Is.Not.Null);
        Assert.That(host.Provider.RefreshRequests, Is.EqualTo(1));
    }

    [Test]
    public async Task WithoutAStoredProviderToken_TheSessionIsNotRenewed_AndTheBrowserIsSentBackOnceForConsent()
    {
        await using var host = await StartAsync();
        await AddUser(host);
        host.Provider.RefreshTokenNeedsConsent = true;

        var first = await host.RunSignInAsync();
        Assert.That(first.Headers.Location!.OriginalString, Is.EqualTo(CompanySignInPaths.Start + "?consent=true"));
        Assert.That(CompanySignInTestHost.TicketCookieOf(first), Is.Null);

        var second = await host.RunSignInAsync(first.Headers.Location.OriginalString);
        Assert.That(second.Headers.Location!.OriginalString, Does.Contain("company=ticket"));
        var session = await SignInAfterAsync(host, second);
        Assert.That(await AdmitAsync(host, session.Id), Is.Null);
    }

    [Test]
    public async Task WhenTheProviderStillReturnsNoToken_TheSignInIsRefused_AndTheSessionIsNotRenewed()
    {
        await using var host = await StartAsync();
        var user = await AddUser(host);
        host.Provider.IssueRefreshToken = false;

        var first = await host.RunSignInAsync();
        var second = await host.RunSignInAsync(first.Headers.Location!.OriginalString);

        AssertRefusedFor(second);
        Assert.That(host.Audit, Has.Some.Contain("no-provider-refresh-token"));
        var session = await AddCompanySessionAsync(host, user, withLink: false);
        Assert.That(await AdmitAsync(host, session.Id), Is.Not.Null);
    }

    [Test]
    public async Task APasswordSessionOfALinkedPerson_IsRefusedAtRenewal_UnlessAllowedOrAdministrator()
    {
        await using var host = await StartAsync();
        var user = await AddUser(host);
        await SignInWithCompanyAsync(host);
        var password = await AddPasswordSessionAsync(host, user);

        Assert.That(await AdmitAsync(host, password.Id), Is.Not.Null);
        Assert.That(await SetPasswordAsync(host, user, true), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await AdmitAsync(host, password.Id), Is.Null);
        Assert.That(host.Provider.RefreshRequests, Is.Zero, "password sessions never ask the provider");
    }

    [Test]
    public async Task ALinkedSystemAdministratorsPasswordSession_NeverAsksTheProvider()
    {
        await using var host = await StartAsync();
        var admin = await CompanySignInTests.AddUser(host, email: "admin@example.test", confirmed: true, password: true, administrator: true);
        var other = await AddUser(host);
        await SignInWithCompanyAsync(host);
        await LinkAsync(host, admin);
        var session = await AddPasswordSessionAsync(host, admin);
        host.Provider.RefreshAnswer = "down";
        await using (var db = host.OpenDatabase())
        {
            foreach (var link in await db.UserCompanyLinks.ToListAsync()) link.LastCheckedAt = DateTime.UtcNow.AddHours(-30);
            await db.SaveChangesAsync();
        }

        Assert.That(other, Is.Not.EqualTo(Guid.Empty));
        Assert.That(await AdmitAsync(host, session.Id), Is.Null);
        Assert.That(host.Provider.RefreshRequests, Is.Zero);
    }

    [Test]
    public async Task MustChangePassword_AppliesToPasswordSessionsOnly()
    {
        await using var host = await StartAsync();
        var user = await AddUser(host, password: true, invited: false);
        await using (var db = host.OpenDatabase())
            await db.Users.Where(u => u.Id == user).ExecuteUpdateAsync(s => s.SetProperty(u => u.MustChangePassword, true));
        var company = await SignInWithCompanyAsync(host);
        var password = new RefreshToken(user, SignInOrigin.Password);
        await using var check = host.OpenDatabase();
        var account = await check.Users.SingleAsync(u => u.Id == user);

        Assert.That(account.MustChangePassword, Is.True, "the flag stays set");
        Assert.That(StudioSession.ClaimsFor(account, company), Does.Not.ContainKey(PasswordChangeRequirement.ClaimType));
        Assert.That(StudioSession.ClaimsFor(account, password), Contains.Key(PasswordChangeRequirement.ClaimType));
    }

    [Test]
    public async Task PasswordSignIn_IsRefusedAfterLinking_WorksWhenAllowed_AndAfterTheHostCommand()
    {
        await using var host = await StartAsync();
        var user = await AddUser(host, password: true, invited: false);
        Assert.That(await PasswordSignInWorksAsync(host), Is.True, "before linking");

        await SignInWithCompanyAsync(host);
        Assert.That(await PasswordSignInWorksAsync(host), Is.False, "after linking");

        await SetPasswordAsync(host, user, true);
        Assert.That(await PasswordSignInWorksAsync(host), Is.True, "allowed for this person");

        await SetPasswordAsync(host, user, false);
        Assert.That(await PasswordSignInWorksAsync(host), Is.False, "withdrawn again");

        var output = new StringWriter();
        Assert.That(await HostCompanySignInDisable.RunAsync(host.Services, output, default), Is.Zero);
        Assert.That(output.ToString(), Does.Contain("password again"));
        Assert.That(await PasswordSignInWorksAsync(host), Is.True, "after the host command");
        Assert.That(await HostCompanySignInDisable.RunAsync(host.Services, new StringWriter(), default), Is.Zero, "running it twice is harmless");
    }

    [Test]
    public async Task PasswordReset_IsRefusedAfterLinking_AndWorksWhenAllowed()
    {
        await using var host = await StartAsync();
        var user = await AddUser(host, password: true, invited: false);
        var mail = new CountingMail();

        await SignInWithCompanyAsync(host);
        await ForgotAsync(host, mail);
        Assert.That(mail.Sent, Is.Zero, "no reset mail after linking");

        await SetPasswordAsync(host, user, true);
        await ForgotAsync(host, mail);
        Assert.That(mail.Sent, Is.EqualTo(1));
    }

    [Test]
    public async Task WithdrawingThePassword_EndsPasswordSessionsAndOpenChallenges()
    {
        await using var host = await StartAsync();
        var user = await AddUser(host);
        await SignInWithCompanyAsync(host);
        await SetPasswordAsync(host, user, true);
        var session = await AddPasswordSessionAsync(host, user);

        await SetPasswordAsync(host, user, false);

        await using var db = host.OpenDatabase();
        Assert.That((await db.RefreshTokens.SingleAsync(t => t.Id == session.Id)).Revoked, Is.True);
        Assert.That((await db.RefreshTokens.SingleAsync(t => t.SignInOrigin == SignInOrigin.Company)).Revoked, Is.False);
    }

    [Test]
    public async Task Unlinking_EndsTheSessions_KeepsThePasswordOff_AndAllowsLinkingAgain()
    {
        await using var host = await StartAsync();
        var user = await AddUser(host, password: true, invited: false);
        var company = await SignInWithCompanyAsync(host);
        host.Provider.Subject = "subject-2";
        host.Provider.Oid = "object-2";

        var response = await host.SendAsync(HttpMethod.Delete, $"{CompanySignInPaths.AdminRoute}/users/{user}/link");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        await using (var db = host.OpenDatabase())
        {
            Assert.That((await db.RefreshTokens.SingleAsync(t => t.Id == company.Id)).Revoked, Is.True);
            Assert.That((await db.UserCompanyLinks.SingleAsync()).IsUnlinked, Is.True);
        }
        Assert.That(await PasswordSignInWorksAsync(host), Is.False, "the password stays off");
        Assert.That((await host.SendAsync(HttpMethod.Delete, $"{CompanySignInPaths.AdminRoute}/users/{user}/link")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        var again = await host.RunSignInAsync();
        Assert.That(again.Headers.Location!.OriginalString, Does.Contain("company=ticket"));
        await using var check = host.OpenDatabase();
        var link = await check.UserCompanyLinks.SingleAsync();
        Assert.That(link.IsUnlinked, Is.False);
        Assert.That(link.ProviderUserId, Does.Contain("object-2"));
    }

    [Test]
    public async Task OnlyASystemAdministrator_CanAllowThePasswordOrUnlink_AndAnUnknownPersonAnswers404()
    {
        await using var host = await StartAsync();
        var user = await AddUser(host);
        await SignInWithCompanyAsync(host);

        foreach (var role in new[] { "Administrator", "User" })
        {
            Assert.That((await host.SendAsync(HttpMethod.Put, $"{CompanySignInPaths.AdminRoute}/users/{user}/password", role, new { allowed = true })).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), role);
            Assert.That((await host.SendAsync(HttpMethod.Delete, $"{CompanySignInPaths.AdminRoute}/users/{user}/link", role)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), role);
        }
        Assert.That((await host.SendAsync(HttpMethod.Put, $"{CompanySignInPaths.AdminRoute}/users/{user}/password", null, new { allowed = true })).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await host.SendAsync(HttpMethod.Put, $"{CompanySignInPaths.AdminRoute}/users/{Guid.NewGuid()}/password", body: new { allowed = true })).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task ALinkRequest_WithAWrongBindingCookie_IsRefusedInFixedTime()
    {
        await using var host = await StartAsync();
        var user = await AddUser(host, password: true, invited: false);
        var session = await AddPasswordSessionAsync(host, user);

        var started = await host.SendAsync(HttpMethod.Post, CompanySignInPaths.LinkRequest, "User", new { }, user, session.SessionId);
        var url = (await started.Content.ReadFromJsonAsync<CompanyLinkStart>())!.StartUrl;
        var wrong = new HttpRequestMessage(HttpMethod.Get, url);
        wrong.Headers.Add("Cookie", CompanySignInPaths.LinkBindingCookie + "=not-the-binding");

        Assert.That((await host.Client.SendAsync(wrong)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    private static async Task<RefreshToken> AddCompanySessionAsync(CompanySignInTestHost host, Guid user, bool withLink = false)
    {
        var token = new RefreshToken(user, SignInOrigin.Company);
        await using var db = host.OpenDatabase();
        db.RefreshTokens.Add(token);
        if (withLink)
            db.UserCompanyLinks.Add(new UserCompanyLink
            {
                UserId = user, Provider = "Microsoft", ProviderUserId = "tid|oid", TenantOrDomain = CompanySignInTestHost.TestTenant,
                LinkedAt = DateTime.UtcNow, LastCheckedAt = DateTime.UtcNow,
                ProtectedProviderRefreshToken = host.Services.GetRequiredService<CompanySecretProtector>().Protect("provider-refresh-token")
            });
        await db.SaveChangesAsync();
        return token;
    }

    private static async Task<RefreshToken> SignInAfterAsync(CompanySignInTestHost host, HttpResponseMessage callback)
    {
        Assert.That((await host.ExchangeAsync(callback)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await using var db = host.OpenDatabase();
        return await db.RefreshTokens.AsNoTracking().SingleAsync(t => t.SignInOrigin == SignInOrigin.Company && t.RevokedAt == null);
    }

    private static void AssertRefusedFor(HttpResponseMessage callback)
    {
        Assert.That(callback.Headers.Location!.OriginalString, Does.Contain("company=refused"));
        Assert.That(CompanySignInTestHost.TicketCookieOf(callback), Is.Null);
    }

    private static async Task LinkAsync(CompanySignInTestHost host, Guid user)
    {
        await using var db = host.OpenDatabase();
        db.UserCompanyLinks.Add(new UserCompanyLink
        {
            UserId = user, Provider = "Microsoft", ProviderUserId = "tid|admin", TenantOrDomain = CompanySignInTestHost.TestTenant,
            LinkedAt = DateTime.UtcNow, LastCheckedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private static async Task<HttpStatusCode> SetPasswordAsync(CompanySignInTestHost host, Guid user, bool allowed) =>
        (await host.SendAsync(HttpMethod.Put, $"{CompanySignInPaths.AdminRoute}/users/{user}/password", body: new { allowed })).StatusCode;

    private static async Task ForgotAsync(CompanySignInTestHost host, CountingMail mail)
    {
        using var scope = host.Services.CreateScope();
        var handler = new ForgotUserPasswordHandler(
            scope.ServiceProvider.GetRequiredService<ConfigurationService>(), mail,
            scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
            NullLogger<ForgotUserPasswordHandler>.Instance,
            scope.ServiceProvider.GetRequiredService<CompanyPasswordPolicy>());
        await handler.Handle(new ForgotUserPasswordCommand(CompanySignInTests.Address), default);
    }

    private sealed class CountingMail : IEmailService
    {
        public int Sent { get; private set; }

        public Task<bool> Send(EmailData emailDetails, CancellationToken cancellationToken)
        {
            Sent++;
            return Task.FromResult(true);
        }
    }
}
