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
    private const string Key = "AGE-SECRET-KEY-1QYPQXPQ9QCRSSZG2PVXQ6RS0ZQG3YYC5Z5TPWXQERGD3C8G7RUSQGPQYEE";
    private const string Recipient = "age1q73he0q5yzfu3d64msd3p6rvksnrwjk3d2598mgtmlqt9wrdr37q2vrn72";
    private const string OtherKey = "AGE-SECRET-KEY-1QYPQXPQ9QCRSSZG2PVXQ6RS0ZQG3YYC5Z5TPWXQERGD3C8G7RUSQGPQYEF";

    [Test]
    public async Task OnlyTheRightKeyConfirmsAndDeletesTheServerCopy()
    {
        using var directory = new AppAuthorizationTestData.TemporaryDirectory();
        var copy = Path.Combine(directory.Path, "backup-key");
        await File.WriteAllTextAsync(copy, Key + "\n");
        var configuration = Configuration(directory.Path);

        Assert.That(BackupKeyHandover.Confirm(configuration, OtherKey, Recipient), Is.EqualTo(BackupKeyConfirmation.Rejected));
        Assert.That(BackupKeyHandover.Confirm(configuration, "", Recipient), Is.EqualTo(BackupKeyConfirmation.Rejected));
        Assert.That(BackupKeyHandover.Confirm(configuration, null, Recipient), Is.EqualTo(BackupKeyConfirmation.Rejected));
        Assert.That(BackupKeyHandover.Confirm(configuration, Recipient, Recipient), Is.EqualTo(BackupKeyConfirmation.Rejected));
        Assert.That(File.Exists(copy), Is.True, "the copy stays after a wrong key");
        Assert.That(File.Exists(Path.Combine(directory.Path, "confirmed")), Is.False);

        Assert.That(BackupKeyHandover.Confirm(configuration, "  " + Key + "\n", Recipient), Is.EqualTo(BackupKeyConfirmation.Confirmed));
        Assert.That(File.Exists(copy), Is.False);
        Assert.That(File.Exists(Path.Combine(directory.Path, "confirmed")), Is.True);
    }

    [Test]
    public void TestingAKeyComparesWithoutNeedingTheCopy()
    {
        Assert.That(BackupKeyProof.Matches(Key, Recipient), Is.True);
        Assert.That(BackupKeyProof.Matches(Key.ToLowerInvariant(), Recipient), Is.True);
        Assert.That(BackupKeyProof.Matches(OtherKey, Recipient), Is.False);
        var file = $"# created: 2026-01-01T00:00:00Z\n# public key: {Recipient}\n{Key}\n";
        Assert.That(BackupKeyProof.Matches(file, Recipient), Is.True);
        Assert.That(BackupKeyProof.Matches(Key, null), Is.False);
        Assert.That(BackupKeyProof.Matches("", Recipient), Is.False);
    }

    [Test]
    public async Task TheKeyIsReadableUntilConfirmedAndThenGone()
    {
        using var directory = new AppAuthorizationTestData.TemporaryDirectory();
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "backup-key"), Key + "\n");
        var configuration = Configuration(directory.Path);

        Assert.That(await BackupKeyHandover.ReadAsync(configuration, CancellationToken.None), Is.EqualTo(Key));
        Assert.That(BackupKeyHandover.Confirm(configuration, Key, Recipient), Is.EqualTo(BackupKeyConfirmation.Confirmed));

        Assert.That(await BackupKeyHandover.ReadAsync(configuration, CancellationToken.None), Is.Null);
        Assert.That(File.Exists(Path.Combine(directory.Path, "confirmed")), Is.True);
        Assert.That(BackupKeyHandover.Confirm(configuration, Key, Recipient), Is.EqualTo(BackupKeyConfirmation.NoKey));
    }

    [Test]
    public async Task NothingIsReadableWithoutAHandoverFolder()
    {
        var configuration = Configuration(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));

        Assert.That(await BackupKeyHandover.ReadAsync(configuration, CancellationToken.None), Is.Null);
        Assert.That(BackupKeyHandover.Confirm(configuration, Key, Recipient), Is.EqualTo(BackupKeyConfirmation.NoKey));
    }

    [Test]
    public async Task OnlyTheOnlySystemAdministratorReadsTheKeyAndNotAfterConfirmation()
    {
        using var directory = new AppAuthorizationTestData.TemporaryDirectory();
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "backup-key"), Key + "\n");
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
        Assert.That(await As(other).ConfirmBackupKey(new BackupKeyBody(Key), default), Is.InstanceOf<NotFoundResult>());
        Assert.That(File.Exists(Path.Combine(directory.Path, "backup-key")), Is.True, "another user cannot confirm it away");

        db.UserRoles.Add(new ApplicationUserRole { UserId = other, RoleId = role.Id });
        await db.SaveChangesAsync();
        Assert.That(await As(first).GetBackupKey(default), Is.InstanceOf<NotFoundResult>(), "a second system administrator ends the handover");

        Assert.That(BackupKeyHandover.Confirm(configuration, Key, Recipient), Is.EqualTo(BackupKeyConfirmation.Confirmed));
        db.UserRoles.Remove(db.UserRoles.Single(r => r.UserId == other));
        await db.SaveChangesAsync();
        Assert.That(await As(first).GetBackupKey(default), Is.InstanceOf<NotFoundResult>(), "after confirmation");
        Assert.That(await Pending(first), Is.False, "nothing left to save");
    }

    [TestCase(nameof(InstallController.GetBackupKey))]
    [TestCase(nameof(InstallController.ConfirmBackupKey))]
    [TestCase(nameof(InstallController.TestBackupKey))]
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
