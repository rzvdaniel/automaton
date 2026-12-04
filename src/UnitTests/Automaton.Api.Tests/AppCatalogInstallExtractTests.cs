using System.IO.Compression;
using Automaton.Api.Models;
using Automaton.Api.Services;
using NUnit.Framework;

namespace Automaton.Api.Tests;

[TestFixture]
public class AppCatalogInstallExtractTests
{
    private static ZipArchive Archive(params (string Path, string Text)[] files)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            foreach (var (path, text) in files)
                using (var writer = new StreamWriter(zip.CreateEntry("repo-abc/tool/" + path).Open())) writer.Write(text);
        stream.Position = 0;
        return new ZipArchive(stream, ZipArchiveMode.Read);
    }

    private static readonly GitAppSource Source = new("owner/repo", "tool", new string('a', 40));

    private static string[] StoredFiles(params (string Path, string Text)[] files)
    {
        using var package = Archive(files);
        var directory = Directory.CreateTempSubdirectory().FullName;
        AppCatalogInstallService.ExtractAsync(package, Source, directory, CancellationToken.None).GetAwaiter().GetResult();
        return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(directory, path).Replace('\\', '/'))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
    }

    [Test]
    public void ExtractAsync_HonoursTheAppsAutomatonignore()
    {
        var stored = StoredFiles(
            ("automaton.json", "{}"),
            (".automatonignore", "node_modules/\n.env\n"),
            ("index.html", "hi"),
            ("node_modules/pkg/index.js", "bundled"),
            (".env", "TOKEN=secret"));

        Assert.Multiple(() =>
        {
            Assert.That(stored, Does.Contain("automaton.json"));
            Assert.That(stored, Does.Contain(".automatonignore"));
            Assert.That(stored, Does.Contain("index.html"));
            Assert.That(stored, Does.Not.Contain("node_modules/pkg/index.js"));
            Assert.That(stored, Does.Not.Contain(".env"));
        });
    }

    [Test]
    public void ExtractAsync_LeavesOutAssistantGuides_AndKeepsNegatedFiles()
    {
        var stored = StoredFiles(
            ("automaton.json", "{}"),
            (".automatonignore", "src/\n!src/server.js\n"),
            ("AGENTS.md", "guide"),
            ("CLAUDE.md", "guide"),
            ("src/server.js", "x"),
            ("src/other.js", "y"));

        Assert.Multiple(() =>
        {
            Assert.That(stored, Does.Not.Contain("AGENTS.md"));
            Assert.That(stored, Does.Not.Contain("CLAUDE.md"));
            Assert.That(stored, Does.Contain("src/server.js"));
            Assert.That(stored, Does.Not.Contain("src/other.js"));
        });
    }
}
