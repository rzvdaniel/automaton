using Automaton.Api.Controllers;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class StoreRedirectTests
{
    [Test]
    public async Task WithPublicFrontKeeper_RedirectsToIt()
    {
        await using var db = CreateDbContext();
        db.WebApps.Add(FrontKeeper("https://live.example.org/"));
        await db.SaveChangesAsync();

        var result = await Controller(db).Get();

        Assert.That(result, Is.TypeOf<RedirectResult>());
        Assert.That(((RedirectResult)result).Url, Is.EqualTo("https://live.example.org/"));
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
        var closed = FrontKeeper("https://a.example.org/");
        closed.RuntimeVisibility = AppRuntimeVisibilities.Private;
        var paused = FrontKeeper("https://b.example.org/");
        paused.IsPaused = true;
        db.WebApps.AddRange(closed, paused);
        await db.SaveChangesAsync();

        Assert.That(await Controller(db).Get(), Is.TypeOf<ContentResult>());
    }

    private static WebApp FrontKeeper(string url) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Front Keeper",
        InstalledFromFolder = "publishing/front-keeper",
        IsPublished = true,
        RuntimeVisibility = AppRuntimeVisibilities.Public,
        PublicUrl = url,
    };

    private static StoreRedirectController Controller(ApplicationDbContext db)
    {
        var http = new DefaultHttpContext();
        http.Request.Host = new HostString("store.example.org");
        return new StoreRedirectController(db) { ControllerContext = new ControllerContext { HttpContext = http } };
    }

    private static ApplicationDbContext CreateDbContext()
        => new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
}
