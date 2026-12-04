using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Runner.Console.Services;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

[TestFixture]
public class AppActionExecutionServiceTests
{
    [Test]
    public void CleanupExpiredArtifacts_RemovesOnlyExpiredActionExecutions()
    {
        var original = Environment.GetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT");
        var root = Path.Combine(Path.GetTempPath(), "automaton-action-cleanup", Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", root);
        try
        {
            var workspace = new RunnerWorkspaceService();
            var service = new AppActionExecutionService(workspace);
            var appId = Guid.NewGuid();
            var targetId = Guid.NewGuid();
            var expired = Path.Combine(workspace.GetAppActionExecutionsDirectory(appId, targetId, "hello"), Guid.NewGuid().ToString("N"));
            var current = Path.Combine(workspace.GetAppActionExecutionsDirectory(appId, targetId, "hello"), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(expired);
            Directory.CreateDirectory(current);
            Directory.SetLastWriteTimeUtc(expired, DateTime.UtcNow.AddDays(-2));

            var removed = service.CleanupExpiredArtifacts();

            Assert.That(removed, Is.EqualTo(1));
            Assert.That(Directory.Exists(expired), Is.False);
            Assert.That(Directory.Exists(current), Is.True);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", original);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void CleanupExpiredArtifacts_SkipsAnExecutionFolderThatCannotBeRead()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") Assert.Ignore("Needs POSIX permissions as a non-root user.");
        var original = Environment.GetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT");
        var root = Path.Combine(Path.GetTempPath(), "automaton-action-cleanup", Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", root);
        string? locked = null;
        try
        {
            var workspace = new RunnerWorkspaceService();
            var service = new AppActionExecutionService(workspace);
            var executions = workspace.GetAppActionExecutionsDirectory(Guid.NewGuid(), Guid.NewGuid(), "hello");
            var expired = Path.Combine(executions, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(expired);
            Directory.SetLastWriteTimeUtc(expired, DateTime.UtcNow.AddDays(-2));
            var other = workspace.GetAppActionExecutionsDirectory(Guid.NewGuid(), Guid.NewGuid(), "upload");
            Directory.CreateDirectory(other);
            locked = other;
            File.SetUnixFileMode(locked, UnixFileMode.None);

            int removed = -1;
            Assert.DoesNotThrow(() => removed = service.CleanupExpiredArtifacts());
            Assert.That(removed, Is.EqualTo(1));
        }
        finally
        {
            if (locked is not null) File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", original);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void CleanupExpiredArtifacts_ToleratesAnExecutionFolderRemovedMidCleanup()
    {
        var original = Environment.GetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT");
        var root = Path.Combine(Path.GetTempPath(), "automaton-action-cleanup", Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", root);
        try
        {
            var workspace = new RunnerWorkspaceService();
            var service = new AppActionExecutionService(workspace);
            var executions = workspace.GetAppActionExecutionsDirectory(Guid.NewGuid(), Guid.NewGuid(), "upload");
            for (var i = 0; i < 300; i++) Directory.CreateDirectory(Path.Combine(executions, i.ToString("x")));
            using var remover = new CancellationTokenSource();
            var removing = Task.Run(() => { foreach (var d in Directory.GetDirectories(executions)) { try { Directory.Delete(d, true); } catch (IOException) { } } });
            Assert.DoesNotThrow(() => { for (var i = 0; i < 20; i++) service.CleanupExpiredArtifacts(DateTime.UtcNow.AddDays(30)); });
            removing.Wait();
            Assert.DoesNotThrow(() => service.CleanupExpiredArtifacts());
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUTOMATON_WORKSPACE_ROOT", original);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
