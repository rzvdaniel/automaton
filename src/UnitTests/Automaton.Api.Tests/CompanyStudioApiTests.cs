using System.Net;
using System.Net.Http.Json;
using Automaton.Api.Entities;
using Automaton.Api.Models;
using Automaton.Api.Services.CompanySignIn;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class CompanyStudioApiTests
{
    [Test]
    public async Task TurnedOffThenSetUpForAnotherTenant_UnlinksEveryone_AndTheyCanLinkAgain()
    {
        await using var host = await CompanySignInTests.StartWorkingAsync();
        await CompanySignInTests.AddUser(host, confirmed: true, password: true);
        Assert.That((await host.ExchangeAsync(await host.RunSignInAsync())).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await host.SendAsync(HttpMethod.Delete, CompanySignInPaths.AdminRoute)).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        await host.SaveAsync(tenant: "fabrikam-tenant");
        var state = await (await host.SendAsync(HttpMethod.Get, CompanySignInPaths.AdminRoute)).Content.ReadFromJsonAsync<CompanySignInState>();
        Assert.That(state!.Waiting!.PeopleToUnlink, Is.EqualTo(1));

        var (location, _) = await host.RunTestSignInAsync();

        Assert.That(location, Does.Contain("test=passed"));
        await using (var db = host.OpenDatabase())
            Assert.That((await db.UserCompanyLinks.SingleAsync()).IsUnlinked, Is.True);
        host.Provider.TenantClaim = "fabrikam-tenant";
        Assert.That((await host.ExchangeAsync(await host.RunSignInAsync())).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await using var again = host.OpenDatabase();
        Assert.That((await again.UserCompanyLinks.SingleAsync()).IsUnlinked, Is.False);
    }

    [Test]
    public async Task ThePublicAddress_ReturnsNothingButTheProviderAndRequired()
    {
        await using var host = await CompanySignInTests.StartWorkingAsync();

        var response = await host.SendAsync(HttpMethod.Get, CompanySignInPaths.Provider, role: null);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("{\"provider\":\"Microsoft\",\"required\":false}"));
    }

    [Test]
    public async Task ThePublicAddress_Answers404_WithoutCompanySignIn()
    {
        await using var host = await CompanySignInTestHost.StartAsync();

        Assert.That((await host.SendAsync(HttpMethod.Get, CompanySignInPaths.Provider, role: null)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task ALinkedPerson_CanBeDeletedPermanently_AndTheLinkGoesWithThem()
    {
        await using var host = await CompanySignInTests.StartWorkingAsync();
        var user = await CompanySignInTests.AddUser(host, confirmed: true, password: true);
        Assert.That((await host.ExchangeAsync(await host.RunSignInAsync())).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        await using (var db = host.OpenDatabase())
        {
            db.RefreshTokens.RemoveRange(db.RefreshTokens);
            db.Users.Remove(await db.Users.SingleAsync(u => u.Id == user));
            await db.SaveChangesAsync();
        }

        await using var check = host.OpenDatabase();
        Assert.That(await check.UserCompanyLinks.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task TheAdministratorAndTheAccountPage_SeeTheLinkOfAPerson()
    {
        await using var host = await CompanySignInTests.StartWorkingAsync();
        var user = await CompanySignInTests.AddUser(host, confirmed: true, password: true);
        Assert.That((await host.ExchangeAsync(await host.RunSignInAsync())).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var seen = await (await host.SendAsync(HttpMethod.Get, $"{CompanySignInPaths.AdminRoute}/users/{user}")).Content.ReadFromJsonAsync<CompanyLinkStatus>();
        var own = await (await host.SendAsync(HttpMethod.Get, CompanySignInPaths.LinkRequest, role: "User", user: user, session: Guid.NewGuid())).Content.ReadFromJsonAsync<CompanyLinkStatus>();

        Assert.That(seen, Is.EqualTo(new CompanyLinkStatus(true, false)));
        Assert.That(own, Is.EqualTo(new CompanyLinkStatus(true, false)));
    }
}
