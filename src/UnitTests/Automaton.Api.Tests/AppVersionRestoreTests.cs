using Automaton.Api.Services;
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
}
