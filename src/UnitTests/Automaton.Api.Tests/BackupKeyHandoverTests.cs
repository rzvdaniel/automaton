using Automaton.Api.Controllers;
using Automaton.Api.Services;
using System.Security.Claims;
using Automaton.Api.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;

namespace Automaton.Api.Tests;

public sealed class BackupKeyHandoverTests
{
    [Test]
    public async Task TheKeyIsReadableUntilConfirmedAndThenGone()
    {
        using var directory = new AppAuthorizationTestData.TemporaryDirectory();
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "backup-key"), "AGE-SECRET-KEY-1TEST\n");
        var configuration = Configuration(directory.Path);

        Assert.That(await BackupKeyHandover.ReadAsync(configuration, CancellationToken.None), Is.EqualTo("AGE-SECRET-KEY-1TEST"));
        Assert.That(BackupKeyHandover.Confirm(configuration), Is.True);

        Assert.That(await BackupKeyHandover.ReadAsync(configuration, CancellationToken.None), Is.Null);
        Assert.That(File.Exists(Path.Combine(directory.Path, "confirmed")), Is.True);
        Assert.That(BackupKeyHandover.Confirm(configuration), Is.False);
    }

    [Test]
    public async Task NothingIsReadableWithoutAHandoverFolder()
    {
        var configuration = Configuration(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));

        Assert.That(await BackupKeyHandover.ReadAsync(configuration, CancellationToken.None), Is.Null);
        Assert.That(BackupKeyHandover.Confirm(configuration), Is.False);
    }

    [Test]
    public async Task OnlyTheOnlySystemAdministratorReadsTheKeyAndNotAfterConfirmation()
    {
        using var directory = new AppAuthorizationTestData.TemporaryDirectory();
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "backup-key"), "AGE-SECRET-KEY-1TEST\n");
        var configuration = Configuration(directory.Path);
        using var db = InstallationTestFixture.Database();
        var role = new ApplicationRole { Id = Guid.NewGuid(), Name = Automaton.Api.Enums.UserRole.SystemAdministrator, NormalizedName = Automaton.Api.Enums.UserRole.SystemAdministrator.ToUpperInvariant() };
        db.Roles.Add(role);
        var first = Guid.NewGuid();
        var other = Guid.NewGuid();
        db.UserRoles.Add(new ApplicationUserRole { UserId = first, RoleId = role.Id });
        await db.SaveChangesAsync();

        InstallController As(Guid? user)
        {
            var controller = new InstallController(null!, configuration, new InstallationTestFixture.SetupEnvironment(), db, null!, null!)
            { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
            if (user is not null)
                controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Value.ToString())], "test"));
            return controller;
        }

        async Task<bool> Pending(Guid? user)
        {
            var result = (OkObjectResult)await As(user).GetBackupKeyPending(default);
            return (bool)result.Value!.GetType().GetProperty("Pending")!.GetValue(result.Value)!;
        }

        Assert.That(await Pending(first), Is.True);
        Assert.That(await Pending(other), Is.False, "anyone else is told no, not refused");
        Assert.That(await As(first).GetBackupKey(default), Is.InstanceOf<OkObjectResult>());
        Assert.That(await As(other).GetBackupKey(default), Is.InstanceOf<NotFoundResult>(), "a user who is not the system administrator");
        Assert.That(await As(null).GetBackupKey(default), Is.InstanceOf<NotFoundResult>(), "no signed-in user");
        Assert.That(await As(other).ConfirmBackupKey(default), Is.InstanceOf<NotFoundResult>());
        Assert.That(File.Exists(Path.Combine(directory.Path, "backup-key")), Is.True, "another user cannot confirm it away");

        db.UserRoles.Add(new ApplicationUserRole { UserId = other, RoleId = role.Id });
        await db.SaveChangesAsync();
        Assert.That(await As(first).GetBackupKey(default), Is.InstanceOf<NotFoundResult>(), "a second system administrator ends the handover");

        Assert.That(BackupKeyHandover.Confirm(configuration), Is.True);
        db.UserRoles.Remove(db.UserRoles.Single(r => r.UserId == other));
        await db.SaveChangesAsync();
        Assert.That(await As(first).GetBackupKey(default), Is.InstanceOf<NotFoundResult>(), "after confirmation");
        Assert.That(await Pending(first), Is.False, "nothing left to save");
    }

    [TestCase(nameof(InstallController.GetBackupKey))]
    [TestCase(nameof(InstallController.ConfirmBackupKey))]
    public void OnlySystemAdministratorsCanReachTheKey(string action)
    {
        var authorize = typeof(InstallController).GetMethod(action)!
            .GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>().Single();

        Assert.That(authorize.Roles, Is.EqualTo(Automaton.Api.Enums.UserRole.SystemAdministrator));
    }

    private static IConfiguration Configuration(string directory)
        => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Installation:BackupKeyHandoverDirectory"] = directory
        }).Build();
}
