using Automaton.Api.Controllers;
using Automaton.Api.Services;
using Microsoft.AspNetCore.Authorization;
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
