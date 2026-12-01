using Automaton.Api.Config;
using Automaton.Api.Controllers;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class StoreRedirectTests
{
    [Test]
    public async Task WithPublicFrontKeeper_RedirectsToIt()
    {
        await using var db = CreateDbContext();
        db.WebApps.Add(FrontKeeper("live"));
        await db.SaveChangesAsync();

        var result = await Controller(db).Get();

        Assert.That(result, Is.TypeOf<RedirectResult>());
        Assert.That(((RedirectResult)result).Url, Is.EqualTo("https://live.apps.example.org/"));
    }

    [Test]
    public async Task WithoutFrontKeeper_ShowsInstallHint()
    {
        await using var db = CreateDbContext();

        var result = await Controller(db).Get();

        Assert.That(result, Is.TypeOf<ContentResult>());
        Assert.That(((ContentResult)result).Content, Does.Contain("Front Keeper").And.Contain("https://studio.example.org"));
    }

    [Test]
    public async Task PrivateOrPausedFrontKeeper_ShowsInstallHint()
    {
        await using var db = CreateDbContext();
        var closed = FrontKeeper("a");
        closed.RuntimeVisibility = AppRuntimeVisibilities.Private;
        var paused = FrontKeeper("b");
        paused.IsPaused = true;
        db.WebApps.AddRange(closed, paused);
        await db.SaveChangesAsync();

        Assert.That(await Controller(db).Get(), Is.TypeOf<ContentResult>());
    }

    [Test]
    public async Task AddressOrOtherRepo_NeverRedirects()
    {
        await using var db = CreateDbContext();
        var address = FrontKeeper("https://attacker.example/");
        var foreign = FrontKeeper("mine");
        foreign.InstalledFromRepo = "someone/else";
        db.WebApps.AddRange(address, foreign);
        await db.SaveChangesAsync();

        Assert.That(await Controller(db).Get(), Is.TypeOf<ContentResult>());
    }

    private static WebApp FrontKeeper(string url) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Front Keeper",
        InstalledFromRepo = "rzvdaniel/automaton-apps",
        InstalledFromFolder = "publishing/front-keeper",
        IsPublished = true,
        RuntimeVisibility = AppRuntimeVisibilities.Public,
        PublicUrl = url,
    };

    private static StoreRedirectController Controller(ApplicationDbContext db)
    {
        var http = new DefaultHttpContext();
        http.Request.Host = new HostString("store.example.org");
        return new StoreRedirectController(db, Options.Create(new PublishedAppsConfig { PublicBaseUrl = "https://apps.example.org" })) { ControllerContext = new ControllerContext { HttpContext = http } };
    }

    private static ApplicationDbContext CreateDbContext()
        => new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
}
