using Automaton.Runner.Console.Services;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

[TestFixture, NonParallelizable]
public sealed class RunnerDeploymentActionRollbackTests
{
    [Test]
    public void RestoreActionRootsRecoversPublishedActionsFromThePreviousSnapshot()
    {
        var previousRoot = Environment.GetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT");
        var root = Path.Combine(Path.GetTempPath(), "automaton-action-rollback", Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", root);
        try
        {
            var workspace = new RunnerWorkspaceService();
            var appId = Guid.NewGuid();
            var targetId = Guid.NewGuid();
            var deployment = new RunnerDeploymentWorkspace(workspace);
            var oldSourceAction = Path.Combine(workspace.GetAppSourceActionsDirectory(appId, targetId), "first");
            var oldRuntimeAction = workspace.GetAppActionCurrentDirectory(appId, targetId, "first");
            Write(Path.Combine(oldSourceAction, "main.py"), "old source");
            Write(Path.Combine(oldRuntimeAction, "main.py"), "old runtime");
            Write(Path.Combine(workspace.GetAppActionRuntimeRoot(appId, targetId, "first"), "versions", "v1", "main.py"), "old version");

            var snapshot = deployment.CreateSnapshotIfNeeded(appId, targetId);
            Write(Path.Combine(oldSourceAction, "main.py"), "new source");
            Write(Path.Combine(oldRuntimeAction, "main.py"), "new runtime");
            Write(Path.Combine(workspace.GetAppActionCurrentDirectory(appId, targetId, "second"), "main.py"), "partial new action");

            deployment.RestoreActionRoots(appId, targetId, snapshot);

            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllText(Path.Combine(oldSourceAction, "main.py")), Is.EqualTo("old source"));
                Assert.That(File.ReadAllText(Path.Combine(oldRuntimeAction, "main.py")), Is.EqualTo("old runtime"));
                Assert.That(File.ReadAllText(Path.Combine(workspace.GetAppActionRuntimeRoot(appId, targetId, "first"), "versions", "v1", "main.py")),
                    Is.EqualTo("old version"));
                Assert.That(Directory.Exists(workspace.GetAppActionRuntimeRoot(appId, targetId, "second")), Is.False);
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", previousRoot);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void SnapshotSkipsActionVersionsAndRollbackKeepsThem()
    {
        var previousRoot = Environment.GetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT");
        var root = Path.Combine(Path.GetTempPath(), "automaton-action-rollback", Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", root);
        try
        {
            var workspace = new RunnerWorkspaceService();
            var appId = Guid.NewGuid();
            var targetId = Guid.NewGuid();
            var deployment = new RunnerDeploymentWorkspace(workspace);
            var actionRoot = workspace.GetAppActionRuntimeRoot(appId, targetId, "first");
            var version = Path.Combine(actionRoot, "versions", "v1", "main.py");
            Write(Path.Combine(workspace.GetAppActionCurrentDirectory(appId, targetId, "first"), "main.py"), "old runtime");
            Write(version, "old version");
            Write(Path.Combine(workspace.GetAppSourceRoot(appId, targetId), "a.txt"), "src");

            var snapshot = deployment.CreateSnapshotIfNeeded(appId, targetId)!;
            Assert.That(Directory.Exists(Path.Combine(snapshot, "artifacts", "current", "actions", "first", "versions")), Is.False);
            Assert.That(File.Exists(Path.Combine(snapshot, "artifacts", "current", "actions", "first", "current", "main.py")), Is.True);

            Write(Path.Combine(workspace.GetAppActionCurrentDirectory(appId, targetId, "first"), "main.py"), "new runtime");
            deployment.RestoreSnapshot(appId, targetId, snapshot);
            deployment.RestoreActionRoots(appId, targetId, snapshot);
            Assert.That(File.ReadAllText(Path.Combine(workspace.GetAppActionCurrentDirectory(appId, targetId, "first"), "main.py")),
                Is.EqualTo("old runtime"));
            Assert.That(File.ReadAllText(version), Is.EqualTo("old version"));

            RunnerDeploymentWorkspace.DeleteDirectoryIfExists(snapshot);
            Assert.That(Directory.Exists(snapshot), Is.False);
            Assert.That(File.ReadAllText(version), Is.EqualTo("old version"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", previousRoot);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void CleanDeployKeepsActionVersionsAndOldSnapshotsAreRemoved()
    {
        var previousRoot = Environment.GetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT");
        var root = Path.Combine(Path.GetTempPath(), "automaton-action-rollback", Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", root);
        try
        {
            var workspace = new RunnerWorkspaceService();
            var appId = Guid.NewGuid();
            var targetId = Guid.NewGuid();
            var deployment = new RunnerDeploymentWorkspace(workspace);
            var version = Path.Combine(workspace.GetAppActionRuntimeRoot(appId, targetId, "first"), "versions", "v1", "main.py");
            Write(Path.Combine(workspace.GetAppActionCurrentDirectory(appId, targetId, "first"), "main.py"), "old runtime");
            Write(version, "old version");
            Write(Path.Combine(workspace.GetAppSourceRoot(appId, targetId), "a.txt"), "src");

            var snapshot = deployment.CreateSnapshotIfNeeded(appId, targetId)!;
            deployment.CleanDeploymentRoots(appId, targetId);
            Assert.That(File.ReadAllText(version), Is.EqualTo("old version"));
            Assert.That(File.Exists(Path.Combine(workspace.GetAppActionCurrentDirectory(appId, targetId, "first"), "main.py")), Is.False);

            deployment.RestoreSnapshot(appId, targetId, snapshot);
            deployment.RestoreActionRoots(appId, targetId, snapshot);
            Assert.That(File.ReadAllText(version), Is.EqualTo("old version"));
            Assert.That(File.ReadAllText(Path.Combine(workspace.GetAppActionCurrentDirectory(appId, targetId, "first"), "main.py")),
                Is.EqualTo("old runtime"));

            deployment.DeleteOldSnapshots(appId, targetId);
            Assert.That(Directory.Exists(snapshot), Is.False);
            Assert.That(File.ReadAllText(version), Is.EqualTo("old version"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", previousRoot);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void RollbackAfterPromotionKeepsExactlyTheTenSavedBuilds()
    {
        var previousRoot = Environment.GetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT");
        var root = Path.Combine(Path.GetTempPath(), "automaton-action-rollback", Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", root);
        try
        {
            var workspace = new RunnerWorkspaceService();
            var appId = Guid.NewGuid();
            var targetId = Guid.NewGuid();
            var deployment = new RunnerDeploymentWorkspace(workspace);
            var versionsRoot = workspace.GetAppActionVersionsDirectory(appId, targetId, "first");
            Write(Path.Combine(workspace.GetAppActionCurrentDirectory(appId, targetId, "first"), "main.py"), "old runtime");
            Write(Path.Combine(workspace.GetAppSourceRoot(appId, targetId), "a.txt"), "src");
            for (var i = 0; i < 10; i++) Write(Path.Combine(versionsRoot, $"v{i:00}", "main.py"), "build");
            var before = Directory.GetDirectories(versionsRoot).Select(Path.GetFileName).Order().ToList();

            var snapshot = deployment.CreateSnapshotIfNeeded(appId, targetId)!;
            deployment.CleanDeploymentRoots(appId, targetId);
            // A promotion archives the old current as one more saved build.
            Write(Path.Combine(versionsRoot, "v99-archived", "main.py"), "archived");

            deployment.RestoreSnapshot(appId, targetId, snapshot);
            deployment.RestoreActionRoots(appId, targetId, snapshot);

            Assert.That(Directory.GetDirectories(versionsRoot).Select(Path.GetFileName).Order().ToList(), Is.EqualTo(before));
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", previousRoot);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
