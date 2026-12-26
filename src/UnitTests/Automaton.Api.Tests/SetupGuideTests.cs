using System.Security.Claims;
using System.Reflection;
using Automaton.Api.Config;
using Automaton.Api.Controllers.Admin;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Home;
using Automaton.Api.ServerBackup;
using Automaton.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class SetupGuideTests
{
    private string statusDirectory = "";

    [SetUp]
    public void SetUp() => statusDirectory = Directory.CreateTempSubdirectory("setup-guide").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(statusDirectory, true);

    private (ApplicationDbContext Db, AdminSetupGuideController Controller, Guid UserId) Create(EmailConfig? file = null)
    {
        var db = AppAuthorizationTestData.CreateDbContext();
        var protection = new EphemeralDataProtectionProvider();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Installation:StatusDirectory"] = statusDirectory }).Build();
        var service = new SetupGuideService(db, configuration, new SmtpSettingsService(db, Options.Create(file ?? new EmailConfig()), protection),
            new BackupStorageSettings(db, protection), null!);
        var userId = Guid.NewGuid();
        var controller = new AdminSetupGuideController(service)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "Test")) } }
        };
        return (db, controller, userId);
    }

    private static async Task<SetupGuideResponse> Read(AdminSetupGuideController controller)
        => (SetupGuideResponse)((OkObjectResult)(await controller.Get(default)).Result!).Value!;

    private static string State(SetupGuideResponse answer, string id) => answer.Steps.Single(step => step.Id == id).State;

    [Test]
    public async Task ANewServerHasSixOpenSteps()
    {
        var (_, controller, _) = Create();
        var answer = await Read(controller);
        Assert.That(answer.Steps.Select(step => step.Id), Is.EqualTo(new[] { "backup-key", "two-factor", "email", "off-site", "people", "first-app" }));
        Assert.That(answer.Steps.Select(step => step.State), Is.All.EqualTo("open"));
        Assert.That(answer, Has.Property("DoneCount").EqualTo(0).And.Property("Hidden").False.And.Property("Finished").False);
    }

    [Test]
    public async Task TheBackupKeyIsDoneOnlyOnceTheServerNoLongerHoldsIt()
    {
        var (_, controller, _) = Create();
        File.WriteAllText(Path.Combine(statusDirectory, "backup.json"), """{"backupRecipient":"age1example","backupKeyCommand":"cat /root/key"}""");
        Assert.That(State(await Read(controller), "backup-key"), Is.EqualTo("open"));

        File.WriteAllText(Path.Combine(statusDirectory, "backup.json"), """{"backupRecipient":"age1example","backupKeyCommand":null}""");
        var answer = await Read(controller);
        Assert.That(State(answer, "backup-key"), Is.EqualTo("done"));
        Assert.That(System.Text.Json.JsonSerializer.Serialize(answer), Does.Not.Contain("cat /root/key").And.Not.Contain("age1example"));
    }

    [Test]
    public async Task TwoFactorIsDoneForThePersonAskingOnly()
    {
        var (db, controller, userId) = Create();
        db.UserTwoFactors.Add(new UserTwoFactor { UserId = Guid.NewGuid(), State = UserTwoFactorState.Enabled, ProtectedSecret = "x" });
        db.UserTwoFactors.Add(new UserTwoFactor { UserId = userId, State = UserTwoFactorState.Pending, ProtectedSecret = "x" });
        await db.SaveChangesAsync();
        Assert.That(State(await Read(controller), "two-factor"), Is.EqualTo("open"));

        db.UserTwoFactors.Single(item => item.UserId == userId).State = UserTwoFactorState.Enabled;
        await db.SaveChangesAsync();
        Assert.That(State(await Read(controller), "two-factor"), Is.EqualTo("done"));
    }

    [Test]
    public async Task EmailIsDoneForWorkingFileSettingsButNotForSavedSettingsNobodyTested()
    {
        var (_, controller, _) = Create(new EmailConfig { EmailHost = "smtp.example.test", EmailPort = 587, EmailAccount = "a@example.test", EmailPassword = "x" });
        Assert.That(State(await Read(controller), "email"), Is.EqualTo("done"));

        var (db, saved, _) = Create();
        var smtp = new SmtpSettingsService(db, Options.Create(new EmailConfig()), new EphemeralDataProtectionProvider());
        await smtp.SaveAsync(new("smtp.example.test", 587, true, "a@example.test", "x", "s@example.test", "h@example.test"), default);
        Assert.That(State(await Read(saved), "email"), Is.EqualTo("open"), "other settings in another key ring cannot be read, so nothing is done");
    }

    [Test]
    public async Task OffSiteStoragePeopleAndFirstAppAreDoneWhenTheirStateExists()
    {
        var (db, controller, userId) = Create();
        db.Users.Add(new ApplicationUser { Id = userId, UserName = "one", PublicUsername = "one", Email = "one@example.test" });
        await db.SaveChangesAsync();
        Assert.That(State(await Read(controller), "people"), Is.EqualTo("open"), "only the administrator");
        db.Users.Add(new ApplicationUser { Id = Guid.NewGuid(), UserName = "two", PublicUsername = "two", Email = "two@example.test" });
        AppAuthorizationTestData.SeedApp(db, Guid.NewGuid(), userId, "mine");
        await db.SaveChangesAsync();
        var answer = await Read(controller);
        Assert.That(State(answer, "people"), Is.EqualTo("done"));
        Assert.That(State(answer, "first-app"), Is.EqualTo("done"));
        Assert.That(State(answer, "off-site"), Is.EqualTo("open"));
    }

    [Test]
    public async Task OptionalStepsCanBeMarkedNotNeededAndUndone()
    {
        var (_, controller, _) = Create();
        foreach (var id in new[] { "email", "off-site", "people", "first-app" })
        {
            Assert.That(await controller.NotNeeded(id, default), Is.TypeOf<NoContentResult>());
            Assert.That(State(await Read(controller), id), Is.EqualTo("notNeeded"));
        }
        Assert.That((await Read(controller)).DoneCount, Is.EqualTo(4));

        Assert.That(await controller.Needed("email", default), Is.TypeOf<NoContentResult>());
        Assert.That(State(await Read(controller), "email"), Is.EqualTo("open"));
    }

    [Test]
    public async Task TheBackupKeyAndTwoFactorStepsRefuseNotNeeded([Values("backup-key", "two-factor")] string id)
    {
        var (_, controller, _) = Create();
        Assert.That(await controller.NotNeeded(id, default), Is.TypeOf<BadRequestObjectResult>());
        Assert.That(State(await Read(controller), id), Is.EqualTo("open"));
        Assert.That(await controller.NotNeeded("nothing", default), Is.TypeOf<NotFoundObjectResult>());
    }

    [Test]
    public async Task HidingIsRememberedPerPersonOnTheServer()
    {
        var (db, controller, _) = Create();
        Assert.That(await controller.Hide(new SetupGuideHiddenRequest(true), default), Is.TypeOf<NoContentResult>());
        Assert.That((await Read(controller)).Hidden, Is.True);
        Assert.That(db.Settings.Count(setting => setting.Key.StartsWith("SetupGuide.Hidden.")), Is.EqualTo(1));

        await controller.Hide(new SetupGuideHiddenRequest(false), default);
        Assert.That((await Read(controller)).Hidden, Is.False);
    }

    [Test]
    public async Task ItIsFinishedWhenEveryStepIsDoneOrNotNeeded()
    {
        var (db, controller, userId) = Create();
        File.WriteAllText(Path.Combine(statusDirectory, "backup.json"), """{"backupRecipient":"age1example"}""");
        db.UserTwoFactors.Add(new UserTwoFactor { UserId = userId, State = UserTwoFactorState.Enabled, ProtectedSecret = "x" });
        await db.SaveChangesAsync();
        foreach (var id in new[] { "email", "off-site", "people", "first-app" }) await controller.NotNeeded(id, default);
        var answer = await Read(controller);
        Assert.That(answer, Has.Property("Finished").True.And.Property("DoneCount").EqualTo(6));
    }

    [Test]
    public void OnlySystemAdministratorsMayCallIt()
    {
        var authorize = typeof(AdminSetupGuideController).GetCustomAttribute<AuthorizeAttribute>();
        Assert.That(authorize!.Roles, Is.EqualTo(UserRole.SystemAdministrator), "anyone else gets 403");
    }
}
