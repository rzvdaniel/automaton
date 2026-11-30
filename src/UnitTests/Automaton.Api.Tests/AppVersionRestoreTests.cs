using Automaton.Api.Data;
using Automaton.Api.Services;
using Automaton.Api.Enums;
using Automaton.Api.Entities;
using Automaton.Core.Enums;
using NUnit.Framework;

namespace Automaton.Api.Tests;

[TestFixture]
public class AppVersionRestoreTests
{
    private string root = null!;

    [SetUp] public void SetUp() => root = Directory.CreateTempSubdirectory().FullName;
    [TearDown] public void TearDown() => Directory.Delete(root, true);

    private string Write(string folder, params (string Path, string Text)[] files)
    {
        var dir = Path.Combine(root, folder);
        foreach (var (path, text) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dir, path))!);
            File.WriteAllText(Path.Combine(dir, path), text);
        }
        return dir;
    }

    [Test]
    public void SwapIn_BringsBackTheSavedFilesAndKeepsTheServerWrittenManifestFields()
    {
        var current = Write("source", ("main.py", "update"), ("automaton.json", """{"appId":"a1","name":"Live","slug":"live","other":"new"}"""));
        var saved = Write("v001", ("main.py", "my edit"), ("automaton.json", """{"appId":"old","name":"Old","slug":"old","other":"edited"}"""));
        var staging = Path.Combine(root, "source.restore-x");
        AppVersionRestoreService.CopyDirectory(saved, staging);

        AppVersionRestoreService.SwapIn(current, staging);

        Assert.That(File.ReadAllText(Path.Combine(current, "main.py")), Is.EqualTo("my edit"));
        var manifest = File.ReadAllText(Path.Combine(current, "automaton.json"));
        Assert.That(manifest, Does.Contain("\"a1\"").And.Contain("\"live\"").And.Contain("edited"));
        Assert.That(Directory.GetDirectories(root).Select(Path.GetFileName), Is.EquivalentTo(new[] { "source", "v001" }));
    }

    [Test]
    public void CopyDirectory_CopiesNestedFilesAndLeavesTheSavedVersionUntouched()
    {
        var saved = Write("v002", ("web/index.html", "<p>hi</p>"));
        var copy = Path.Combine(root, "copy");
        AppVersionRestoreService.CopyDirectory(saved, copy);
        Assert.That(File.ReadAllText(Path.Combine(copy, "web", "index.html")), Is.EqualTo("<p>hi</p>"));
        Assert.That(File.Exists(Path.Combine(saved, "web", "index.html")), Is.True);
    }

    private sealed class Rig : IDisposable
    {
        public readonly Guid OwnerId = Guid.NewGuid(), ReaderId = Guid.NewGuid(), StrangerId = Guid.NewGuid(), AppId = Guid.NewGuid();
        public readonly AppAuthorizationTestData.TemporaryDirectory Temp = new();
        public readonly ApplicationDbContext Db = AppAuthorizationTestData.CreateDbContext();
        public AppFileStorageService Storage = null!;

        public Rig()
        {
            AppAuthorizationTestData.SeedApp(Db, AppId, OwnerId, "restore-app");
            var projectId = Guid.NewGuid();
            Db.Projects.Add(AppAuthorizationTestData.CreateProject(projectId, OwnerId, "project"));
            Db.ProjectMembers.Add(new ProjectMember { ProjectId = projectId, UserId = ReaderId, Role = ProjectRole.Viewer, JoinedAt = DateTime.UtcNow, IsActive = true });
            Db.ProjectApps.Add(new ProjectApp { ProjectId = projectId, WebAppId = AppId, AddedAt = DateTime.UtcNow, AddedBy = OwnerId });
            Db.SaveChanges();
        }

        public AppVersionRestoreService As(Guid userId)
        {
            var apps = AppAuthorizationTestServiceFactory.CreateAppsService(Db, userId, Temp.Path, out Storage);
            var authorization = new ResourceAuthorizationService(Db, AppAuthorizationTestServiceFactory.CreateUserContextService(userId));
            return new AppVersionRestoreService(Db, new AppVersionService(Db, Storage), Storage, apps, authorization, null!);
        }

        public async Task SaveVersionAsync(AppVersionService versions, string text)
        {
            var source = Storage.GetAppSourceDirectoryPath(OwnerId, AppId);
            Directory.CreateDirectory(source);
            await File.WriteAllTextAsync(Path.Combine(source, "main.py"), text);
            await versions.CreateSnapshotAsync(AppId, OwnerId, AppVersionTrigger.ManualSave, summary: text);
        }

        public string Source => Storage.GetAppSourceDirectoryPath(OwnerId, AppId);
        public void Dispose() { Db.Dispose(); Temp.Dispose(); }
    }

    [Test]
    public async Task RestoreAndList_AnswerStrangersWith404_ReadersWith403_AndUnknownOrPrunedVersionsWithAnError()
    {
        using var rig = new Rig();
        var owner = rig.As(rig.OwnerId);
        await rig.SaveVersionAsync(new AppVersionService(rig.Db, rig.Storage), "one");

        Assert.ThrowsAsync<KeyNotFoundException>(() => rig.As(rig.StrangerId).ListAsync(rig.AppId, rig.StrangerId, default));
        Assert.ThrowsAsync<KeyNotFoundException>(() => rig.As(rig.StrangerId).RestoreFilesAsync(rig.AppId, 1, rig.StrangerId, default));
        Assert.ThrowsAsync<UnauthorizedAccessException>(() => rig.As(rig.ReaderId).RestoreFilesAsync(rig.AppId, 1, rig.ReaderId, default));
        Assert.ThrowsAsync<KeyNotFoundException>(() => owner.RestoreFilesAsync(rig.AppId, 99, rig.OwnerId, default));

        Directory.Delete(rig.Storage.GetAppVersionDirectoryPath(rig.OwnerId, rig.AppId), true);
        var listed = await owner.ListAsync(rig.AppId, rig.OwnerId, default);
        Assert.That(listed.Single().Restorable, Is.False);
        Assert.ThrowsAsync<InvalidOperationException>(() => owner.RestoreFilesAsync(rig.AppId, 1, rig.OwnerId, default));
    }

    [Test]
    public async Task RestoreFiles_BringsBackTheOldestKeptVersion_AndSavesTheCurrentFilesFirst()
    {
        using var rig = new Rig();
        var owner = rig.As(rig.OwnerId);
        var versions = new AppVersionService(rig.Db, rig.Storage);
        for (var i = 1; i <= AppFileStorageService.MaximumRetainedVersionSnapshots; i++) await rig.SaveVersionAsync(versions, $"text {i}");
        await File.WriteAllTextAsync(Path.Combine(rig.Source, "main.py"), "current");

        await owner.RestoreFilesAsync(rig.AppId, 1, rig.OwnerId, default);

        Assert.That(File.ReadAllText(Path.Combine(rig.Source, "main.py")), Is.EqualTo("text 1"));
        var listed = await owner.ListAsync(rig.AppId, rig.OwnerId, default);
        Assert.That(listed.First().Summary, Is.EqualTo("Before restoring version 1"));
        Assert.That(listed.First().Restorable, Is.True);
    }
}
