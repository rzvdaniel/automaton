using System.Net;
using System.Net.Http.Json;
using System.Security.Authentication;
using Automaton.Api.Application.Commands;
using Automaton.Api.Authentication;
using Automaton.Api.Application.Commands.Handlers;
using Automaton.Api.Entities;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Api.Services.CompanySignIn;
using Automaton.Api.Services.Interfaces;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class CompanyRequireTests
{
    private const string Route = CompanySignInPaths.AdminRoute;
    private const string AdministratorAddress = "admin@example.test";

    private static async Task<CompanySignInTestHost> StartRequiringAsync()
    {
        var host = await CompanySignInTests.StartWorkingAsync();
        await CompanySignInTests.AddUser(host, AdministratorAddress, confirmed: true, password: true, administrator: true);
        Assert.That(await SetRequireAsync(host, true), Is.EqualTo(HttpStatusCode.NoContent));
        return host;
    }

    private static async Task<HttpStatusCode> SetRequireAsync(CompanySignInTestHost host, bool require) =>
        (await host.SendAsync(HttpMethod.Put, Route + "/require", body: new CompanySignInRequireRequest(require))).StatusCode;

    private static async Task<bool> PasswordSignInWorksAsync(CompanySignInTestHost host, string address)
    {
        using var scope = host.Services.CreateScope();
        try
        {
            await scope.ServiceProvider.GetRequiredService<PasswordSignInService>().SignInAsync(address, CompanySignInTests.Password, default);
            return true;
        }
        catch (InvalidCredentialsException)
        {
            return false;
        }
    }

    private static async Task<bool> ResetIsMailedAsync(CompanySignInTestHost host, string address)
    {
        var mail = new CountingMail();
        using var scope = host.Services.CreateScope();
        var handler = new ForgotUserPasswordHandler(
            scope.ServiceProvider.GetRequiredService<ConfigurationService>(), mail,
            scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
            NullLogger<ForgotUserPasswordHandler>.Instance,
            scope.ServiceProvider.GetRequiredService<CompanyPasswordPolicy>());
        await handler.Handle(new ForgotUserPasswordCommand(address), default);
        return mail.Sent > 0;
    }

    private static async Task<bool> RenewalIsRefusedAsync(CompanySignInTestHost host, Guid tokenId)
    {
        using var scope = host.Services.CreateScope();
        var token = await scope.ServiceProvider.GetRequiredService<Automaton.Api.Data.ApplicationDbContext>().RefreshTokens.SingleAsync(t => t.Id == tokenId);
        try
        {
            await scope.ServiceProvider.GetRequiredService<CompanySessionGuard>().AdmitAsync(token, default);
            return false;
        }
        catch (AuthenticationException)
        {
            return true;
        }
    }

    private static async Task<RefreshToken> AddPasswordSessionAsync(CompanySignInTestHost host, Guid user)
    {
        var token = new RefreshToken(user, SignInOrigin.Password);
        await using var db = host.OpenDatabase();
        db.RefreshTokens.Add(token);
        await db.SaveChangesAsync();
        return token;
    }

    private static async Task LinkAsync(CompanySignInTestHost host, Guid user, bool passwordAllowed, string providerUserId = "tid|person")
    {
        await using var db = host.OpenDatabase();
        db.UserCompanyLinks.Add(new UserCompanyLink
        {
            UserId = user, Provider = "Microsoft", ProviderUserId = providerUserId, TenantOrDomain = CompanySignInTestHost.TestTenant,
            PasswordAllowed = passwordAllowed, LinkedAt = DateTime.UtcNow, LastCheckedAt = DateTime.UtcNow,
            ProtectedProviderRefreshToken = host.Services.GetRequiredService<CompanySecretProtector>().Protect("provider-refresh-token")
        });
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task Require_RefusesPasswordSignInResetAndRenewal_ForAPersonWithoutALink()
    {
        await using var host = await StartRequiringAsync();
        var user = await CompanySignInTests.AddUser(host, confirmed: true, password: true);
        var session = await AddPasswordSessionAsync(host, user);

        Assert.That(await PasswordSignInWorksAsync(host, CompanySignInTests.Address), Is.False);
        Assert.That(await ResetIsMailedAsync(host, CompanySignInTests.Address), Is.False);
        Assert.That(await RenewalIsRefusedAsync(host, session.Id), Is.True);
    }

    [Test]
    public async Task Require_RefusesAPersonWhosePasswordWasAllowed()
    {
        await using var host = await StartRequiringAsync();
        var user = await CompanySignInTests.AddUser(host, confirmed: true, password: true);
        await LinkAsync(host, user, passwordAllowed: true);
        var session = await AddPasswordSessionAsync(host, user);

        Assert.That(await PasswordSignInWorksAsync(host, CompanySignInTests.Address), Is.False);
        Assert.That(await ResetIsMailedAsync(host, CompanySignInTests.Address), Is.False);
        Assert.That(await RenewalIsRefusedAsync(host, session.Id), Is.True);
    }

    [Test]
    public async Task Require_NeverRefusesASystemAdministrator()
    {
        await using var host = await StartRequiringAsync();
        await using var db = host.OpenDatabase();
        var administrator = await db.Users.Where(u => u.Email == AdministratorAddress).Select(u => u.Id).SingleAsync();
        var session = await AddPasswordSessionAsync(host, administrator);

        Assert.That(await PasswordSignInWorksAsync(host, AdministratorAddress), Is.True);
        Assert.That(await ResetIsMailedAsync(host, AdministratorAddress), Is.True);
        Assert.That(await RenewalIsRefusedAsync(host, session.Id), Is.False);
    }

    [Test]
    public async Task TurningRequireOff_RestoresThePassword_ForAPersonWithoutALink()
    {
        await using var host = await StartRequiringAsync();
        await CompanySignInTests.AddUser(host, confirmed: true, password: true);
        Assert.That(await PasswordSignInWorksAsync(host, CompanySignInTests.Address), Is.False);

        Assert.That(await SetRequireAsync(host, false), Is.EqualTo(HttpStatusCode.NoContent));

        Assert.That(await PasswordSignInWorksAsync(host, CompanySignInTests.Address), Is.True);
        Assert.That(await ResetIsMailedAsync(host, CompanySignInTests.Address), Is.True);
    }

    [Test]
    public async Task TurningRequireOn_EndsPasswordSessionsAndChallenges_ExceptForAdministrators()
    {
        await using var host = await CompanySignInTests.StartWorkingAsync();
        var administrator = await CompanySignInTests.AddUser(host, AdministratorAddress, confirmed: true, password: true, administrator: true);
        var user = await CompanySignInTests.AddUser(host, confirmed: true, password: true);
        var userSession = await AddPasswordSessionAsync(host, user);
        var administratorSession = await AddPasswordSessionAsync(host, administrator);
        await using (var db = host.OpenDatabase())
        {
            db.LoginChallenges.Add(new LoginChallenge { Id = Guid.NewGuid(), TokenHash = "t", UserId = user, Purpose = "signin", SignInOrigin = SignInOrigin.Password, ExpiresAt = DateTime.UtcNow.AddMinutes(5) });
            await db.SaveChangesAsync();
        }

        Assert.That(await SetRequireAsync(host, true), Is.EqualTo(HttpStatusCode.NoContent));

        await using var check = host.OpenDatabase();
        Assert.That((await check.RefreshTokens.SingleAsync(t => t.Id == userSession.Id)).Revoked, Is.True);
        Assert.That((await check.RefreshTokens.SingleAsync(t => t.Id == administratorSession.Id)).Revoked, Is.False);
        Assert.That(await check.LoginChallenges.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task APassedTestWithAnotherTenant_UnlinksEveryone_AndTheyCanLinkAgain()
    {
        await using var host = await CompanySignInTests.StartWorkingAsync();
        var user = await CompanySignInTests.AddUser(host, confirmed: true, password: true);
        Assert.That((await host.ExchangeAsync(await host.RunSignInAsync())).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await host.SaveAsync(tenant: "fabrikam-tenant");
        Assert.That((await State(host)).Waiting!.PeopleToUnlink, Is.EqualTo(1));

        var (location, _) = await host.RunTestSignInAsync();
        Assert.That(location, Does.Contain("test=passed"));

        await using (var db = host.OpenDatabase())
        {
            Assert.That((await db.UserCompanyLinks.SingleAsync()).IsUnlinked, Is.True);
            Assert.That(await db.RefreshTokens.CountAsync(t => t.UserId == user && t.RevokedAt == null), Is.Zero);
        }
        Assert.That(host.Audit, Has.Some.Contain("peopleUnlinked"));
        host.Provider.TenantClaim = "fabrikam-tenant";
        Assert.That((await host.ExchangeAsync(await host.RunSignInAsync())).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await using var again = host.OpenDatabase();
        Assert.That((await again.UserCompanyLinks.SingleAsync()).IsUnlinked, Is.False);
    }

    [Test]
    public async Task APassedTestWithAnotherProvider_UnlinksEveryone()
    {
        await using var host = await CompanySignInTests.StartWorkingAsync();
        var user = await CompanySignInTests.AddUser(host, confirmed: true, password: true);
        await LinkAsync(host, user, passwordAllowed: false);
        await host.SaveAsync(provider: "Google", tenant: "example.test");
        Assert.That((await State(host)).Waiting!.PeopleToUnlink, Is.EqualTo(1));
        await using var db = host.OpenDatabase();
        var waiting = await db.CompanySignInSettings.SingleAsync(x => !x.IsWorking);
        var store = host.Services.CreateScope().ServiceProvider.GetRequiredService<CompanySettingsStore>();

        Assert.That(await store.PromoteWaitingAsync(waiting.Id, default), Is.EqualTo(1));

        await using var check = host.OpenDatabase();
        Assert.That((await check.UserCompanyLinks.SingleAsync()).IsUnlinked, Is.True);
    }

    [Test]
    public async Task ANewSecretForTheSameTenant_KeepsTheLinksAndRequire()
    {
        await using var host = await StartRequiringAsync();
        var user = await CompanySignInTests.AddUser(host, confirmed: true, password: true);
        await LinkAsync(host, user, passwordAllowed: false);
        host.Provider.ExpectedSecret = "new-secret";
        await host.SaveAsync(secret: "new-secret");
        Assert.That((await State(host)).Waiting!.PeopleToUnlink, Is.Zero);

        var (location, _) = await host.RunTestSignInAsync();

        Assert.That(location, Does.Contain("test=passed"));
        await using var db = host.OpenDatabase();
        Assert.That((await db.UserCompanyLinks.SingleAsync()).IsUnlinked, Is.False);
        Assert.That((await State(host)).Working!.RequireForEveryone, Is.True);
    }

    [Test]
    public async Task AFailedTest_UnlinksNobody()
    {
        await using var host = await CompanySignInTests.StartWorkingAsync();
        var user = await CompanySignInTests.AddUser(host, confirmed: true, password: true);
        await LinkAsync(host, user, passwordAllowed: false);
        await host.SaveAsync(tenant: "fabrikam-tenant");
        host.Provider.TenantClaim = "some-other-tenant";

        var (location, _) = await host.RunTestSignInAsync();

        Assert.That(location, Does.Contain("test=failed"));
        await using var db = host.OpenDatabase();
        Assert.That((await db.UserCompanyLinks.SingleAsync()).IsUnlinked, Is.False);
    }

    [Test]
    public async Task ATemporaryProviderError_KeepsTheSessionWithinTwentyFourHours()
    {
        await using var host = await CompanySignInTests.StartWorkingAsync();
        var user = await CompanySignInTests.AddUser(host, confirmed: true);
        await LinkAsync(host, user, passwordAllowed: false);
        var session = new RefreshToken(user, SignInOrigin.Company);
        await using (var db = host.OpenDatabase())
        {
            db.RefreshTokens.Add(session);
            await db.SaveChangesAsync();
        }
        host.Provider.RefreshAnswer = "temporary";

        Assert.That(await RenewalIsRefusedAsync(host, session.Id), Is.False);
        await using var check = host.OpenDatabase();
        Assert.That((await check.RefreshTokens.SingleAsync(t => t.Id == session.Id)).Revoked, Is.False);
    }

    [TestCase("disabled")]
    [TestCase("interaction_required")]
    public async Task AnAnswerThatTheProviderNoLongerAcceptsThePerson_EndsTheSession(string answer)
    {
        await using var host = await CompanySignInTests.StartWorkingAsync();
        var user = await CompanySignInTests.AddUser(host, confirmed: true);
        await LinkAsync(host, user, passwordAllowed: false);
        var session = new RefreshToken(user, SignInOrigin.Company);
        await using (var db = host.OpenDatabase())
        {
            db.RefreshTokens.Add(session);
            await db.SaveChangesAsync();
        }
        host.Provider.RefreshAnswer = answer;

        Assert.That(await RenewalIsRefusedAsync(host, session.Id), Is.True);
        await using var check = host.OpenDatabase();
        Assert.That((await check.RefreshTokens.SingleAsync(t => t.Id == session.Id)).Revoked, Is.True);
    }

    private static async Task<CompanySignInState> State(CompanySignInTestHost host) =>
        (await (await host.SendAsync(HttpMethod.Get, Route)).Content.ReadFromJsonAsync<CompanySignInState>())!;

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
