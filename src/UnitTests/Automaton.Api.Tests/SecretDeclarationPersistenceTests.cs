using Automaton.Api.Services;
using Automaton.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Tests;

/// <summary>
/// The Runner loads secrets while it starts a new runtime, before the deployment finalizes the contract,
/// so a deployment stores its secret declarations first and leaves the rest of the contract alone.
/// </summary>
public sealed class SecretDeclarationPersistenceTests
{
    [Test]
    public async Task StoresOnlyTheDeclarationsOfTheIncomingPackage()
    {
        var db = AppAuthorizationTestData.CreateDbContext();
        var appId = Guid.NewGuid();
        AppAuthorizationTestData.SeedApp(db, appId, Guid.NewGuid(), "app");
        var app = await db.WebApps.SingleAsync(item => item.Id == appId);
        app.ApplicationContractJson = ApplicationContractSerialization.Serialize(new ApplicationContract { Runtime = { Port = 8080 } });
        await db.SaveChangesAsync();
        var service = new DeploymentPackageFinalizationService(db, null!, null!, null!);

        await service.PersistSecretDeclarationsAsync(appId, new ApplicationContract
        {
            Runtime = { Port = 9090 },
            Secrets = [new() { Name = "STRIPE_KEY" }],
            Permissions = ["backups:read"],
            Settings = [new() { Name = "S3_REGION", Default = "us-east-1" }],
            Schedules = [new() { Name = "Nightly", Action = "upload", Cron = "30 3 * * *" }]
        }, CancellationToken.None);

        var stored = ApplicationContractSerialization.Deserialize((await db.WebApps.SingleAsync(item => item.Id == appId)).ApplicationContractJson);
        Assert.Multiple(() =>
        {
            Assert.That(stored.Secrets.Select(secret => secret.Name), Is.EqualTo(new[] { "STRIPE_KEY" }));
            Assert.That(stored.Permissions, Is.EqualTo(new[] { "backups:read" }));
            Assert.That(stored.Settings.Single().Default, Is.EqualTo("us-east-1"));
            Assert.That(stored.Schedules.Single().Cron, Is.EqualTo("30 3 * * *"));
            Assert.That(stored.Runtime.Port, Is.EqualTo(8080), "the rest of the contract changes only when the deployment succeeds");
        });
    }

    [Test]
    public async Task AStaticSiteThatBecomesARunningAppMayAskForAConnection()
    {
        var db = AppAuthorizationTestData.CreateDbContext();
        var appId = Guid.NewGuid();
        AppAuthorizationTestData.SeedApp(db, appId, Guid.NewGuid(), "app");
        var app = await db.WebApps.SingleAsync(item => item.Id == appId);
        var command = new ApplicationCommandSpec { Executable = "sh" };
        app.ApplicationContractJson = ApplicationContractSerialization.Serialize(new() { Build = { Command = command, OutputDirectory = "dist" } });
        await db.SaveChangesAsync();

        await new DeploymentPackageFinalizationService(db, null!, null!, null!).PersistSecretDeclarationsAsync(appId, new ApplicationContract
        {
            Runtime = { Command = command },
            Permissions = ["backups:read"],
            Connections = [new() { Name = "LOGS", App = "logs", Offer = "search" }]
        }, CancellationToken.None);

        var stored = ApplicationContractSerialization.Deserialize((await db.WebApps.SingleAsync(item => item.Id == appId)).ApplicationContractJson);
        Assert.That((stored.IsStaticSite, stored.Permissions.Count, stored.Connections.Count), Is.EqualTo((true, 1, 0)));
    }

    [Test]
    public async Task LeavesAnUnreadableStoredContractUntouched()
    {
        var db = AppAuthorizationTestData.CreateDbContext();
        var appId = Guid.NewGuid();
        AppAuthorizationTestData.SeedApp(db, appId, Guid.NewGuid(), "app");
        var app = await db.WebApps.SingleAsync(item => item.Id == appId);
        app.ApplicationContractJson = """{"frontend":{}}""";
        await db.SaveChangesAsync();

        await new DeploymentPackageFinalizationService(db, null!, null!, null!).PersistSecretDeclarationsAsync(
            appId, new ApplicationContract { Secrets = [new() { Name = "KEY" }] }, CancellationToken.None);

        Assert.That((await db.WebApps.SingleAsync(item => item.Id == appId)).ApplicationContractJson, Is.EqualTo("""{"frontend":{}}"""));
    }
}
