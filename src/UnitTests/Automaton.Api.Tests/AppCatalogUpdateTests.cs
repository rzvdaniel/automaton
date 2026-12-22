using System.IO.Compression;
using Automaton.Api.Models;
using Automaton.Core.Models;
using Automaton.Api.Services;
using NUnit.Framework;

namespace Automaton.Api.Tests;

[TestFixture]
public class AppCatalogUpdateTests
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

    private static string Folder(params (string Path, string Text)[] files)
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        foreach (var (path, text) in files) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dir, path))!); File.WriteAllText(Path.Combine(dir, path), text); }
        return dir;
    }

    private static readonly GitAppSource Source = new("owner/repo", "tool", new string('a', 40));

    [Test]
    public void MissingSchedules_AreTheDeclaredOnesTheAppLacks_ByNameOrByTheSameActionAndTiming()
    {
        var appId = Guid.NewGuid();
        var declared = new[]
        {
            new ApplicationScheduleDeclaration { Name = "Pick up", Action = "pick-up", Cron = "*/10 * * * *" },
            new ApplicationScheduleDeclaration { Name = "Tidy", Action = "tidy", IntervalSeconds = 3600 },
            new ApplicationScheduleDeclaration { Name = "Report", Action = "report", Cron = "0 8 * * *" }
        };
        var existing = new[]
        {
            new Automaton.Api.Entities.ActionSchedule { Name = "Keeper: tidy", ActionKey = "tidy", IntervalSeconds = 60 },
            new Automaton.Api.Entities.ActionSchedule { Name = "Mine", ActionKey = "report", CronExpression = "0 8 * * *" }
        };

        var missing = AppCatalogUpdateService.MissingSchedules(appId, "Keeper", declared, existing);

        Assert.That(missing, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(missing[0].Name, Is.EqualTo("Keeper: Pick up"));
            Assert.That(missing[0].ActionKey, Is.EqualTo("pick-up"));
            Assert.That(missing[0].ScheduleType, Is.EqualTo("Cron"));
            Assert.That(missing[0].CronExpression, Is.EqualTo("*/10 * * * *"));
            Assert.That(missing[0].ApplicationId, Is.EqualTo(appId));
            Assert.That(AppCatalogUpdateService.MissingSchedules(appId, "Keeper", declared, [.. existing, new Automaton.Api.Entities.ActionSchedule { Name = "keeper: pick up" }]), Is.Empty);
        });
    }

    [Test]
    public void WithDeploy_CarriesTheFailureAndOnlyTheCommitTheServerRecorded()
    {
        var none = new AppCatalogUpdateModel(false, "a", null, null, false, [], [], []);
        var legacy = AppCatalogUpdateService.WithDeploy(none, "boom", null, hasDeployed: true);
        var recorded = AppCatalogUpdateService.WithDeploy(none, "boom", "b", hasDeployed: true);
        Assert.Multiple(() =>
        {
            Assert.That(legacy.DeployFailed, Is.True);
            Assert.That(legacy.RunningCommit, Is.Null, "an unrecorded commit is not guessed");
            Assert.That(legacy.HasPreviousVersion, Is.True);
            Assert.That(recorded.RunningCommit, Is.EqualTo("b"));
        });
    }

    [Test]
    public void SourceFingerprint_ChangesWhenAFileIsEdited_AddedOrRemoved_SoACachedAnswerIsNotReused()
    {
        var directory = Path.Combine(Path.GetTempPath(), "e2e-1149-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var file = Path.Combine(directory, "index.html");
            File.WriteAllText(file, "hi");
            var untouched = AppCatalogUpdateService.SourceFingerprint(directory);
            Assert.That(AppCatalogUpdateService.SourceFingerprint(directory), Is.EqualTo(untouched));

            File.WriteAllText(file, "hi");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(1));
            var rewritten = AppCatalogUpdateService.SourceFingerprint(directory);
            File.WriteAllText(Path.Combine(directory, "extra.txt"), "x");
            var added = AppCatalogUpdateService.SourceFingerprint(directory);
            File.Delete(Path.Combine(directory, "extra.txt"));
            File.Delete(file);

            Assert.Multiple(() =>
            {
                Assert.That(rewritten, Is.Not.EqualTo(untouched), "same size, new time");
                Assert.That(added, Is.Not.EqualTo(rewritten));
                Assert.That(AppCatalogUpdateService.SourceFingerprint(directory), Is.Not.EqualTo(added));
                Assert.That(AppCatalogUpdateService.SourceFingerprint(directory + "-missing"), Is.EqualTo("none"));
            });
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Test]
    public void IsEdited_IsFalseForUntouchedFiles_AndTrueForChangedAddedOrMissingFiles()
    {
        var original = new[] { ("automaton.json", "{}"), ("index.html", "hi") };
        Assert.Multiple(() =>
        {
            Assert.That(AppCatalogUpdateService.IsEdited(Archive(original), Source, Folder(original)), Is.False);
            Assert.That(AppCatalogUpdateService.IsEdited(Archive(original), Source, Folder(("automaton.json", "{}"), ("index.html", "changed"))), Is.True);
            Assert.That(AppCatalogUpdateService.IsEdited(Archive(original), Source, Folder(("automaton.json", "{}"), ("index.html", "hi"), ("extra.txt", "x"))), Is.True);
            Assert.That(AppCatalogUpdateService.IsEdited(Archive(original), Source, Folder(("automaton.json", "{}"))), Is.True);
        });
    }

    [Test]
    public void EditedFiles_ListsEachChangedAddedAndRemovedFile_WithALineDiffOfTextFiles()
    {
        var original = new[] { ("automaton.json", "{}"), ("index.html", "one\ntwo\nthree"), ("gone.txt", "x") };
        var files = AppCatalogUpdateService.EditedFiles(Archive(original), Source, Folder(("automaton.json", "{}"), ("index.html", "one\n2\nthree"), ("new.txt", "n")));

        Assert.That(files.Select(f => (f.Path, f.Status)), Is.EquivalentTo(new[] { ("index.html", "changed"), ("gone.txt", "removed"), ("new.txt", "added") }));
        var changed = files.Single(f => f.Path == "index.html");
        Assert.Multiple(() =>
        {
            Assert.That(changed.Diff, Does.Contain("- two").And.Contain("+ 2").And.Contain("  one"));
            Assert.That(files.Single(f => f.Path == "new.txt").Diff, Does.Contain("+ n"));
        });
    }

    [Test]
    public void WithoutDiffs_KeepsFileNamesButNoSourceForMembersWhoCannotUpdate()
    {
        var files = new[] { new CatalogEditedFile("a.js", "changed", false, "+ key=secret") };
        var model = AppCatalogUpdateService.WithoutDiffs(new AppCatalogUpdateModel(true, "a", "b", null, true, [], [], [], EditedFiles: files));
        Assert.That(model.EditedFiles!.Single(), Has.Property("Path").EqualTo("a.js").And.Property("Diff").Null);
    }

    [Test]
    public void EditedFiles_SaysBinaryFileChangedWithoutADiff()
    {
        var dir = Folder(("automaton.json", "{}"));
        File.WriteAllBytes(Path.Combine(dir, "logo.bin"), [1, 0, 2]);
        var files = AppCatalogUpdateService.EditedFiles(Archive(("automaton.json", "{}")), Source, dir);
        Assert.That(files.Single(), Has.Property("Binary").True.And.Property("Diff").Null);
    }

    [Test]
    public void EditedFiles_AreEmptyForUntouchedFiles_AndEditsEqualToANewerVersionAreNotEditedAgainstIt()
    {
        var installed = new[] { ("automaton.json", "{}"), ("index.html", "hi") };
        var newer = new[] { ("automaton.json", "{}"), ("index.html", "hi v2") };
        var branchBuild = Folder(("automaton.json", "{}"), ("index.html", "hi v2"));
        Assert.Multiple(() =>
        {
            Assert.That(AppCatalogUpdateService.EditedFiles(Archive(installed), Source, Folder(installed)), Is.Empty);
            Assert.That(AppCatalogUpdateService.EditedFiles(Archive(installed), Source, branchBuild), Has.Count.EqualTo(1));
            Assert.That(AppCatalogUpdateService.IsEdited(Archive(newer), Source, branchBuild), Is.False);
            Assert.That(AppCatalogUpdateService.IsEdited(Archive(newer), Source, Folder(("automaton.json", "{}"), ("index.html", "mine"))), Is.True);
        });
    }

    [Test]
    public void Diff_ShowsOnlyChangedLinesWithContext_AndRefusesVeryLongFiles()
    {
        var before = string.Join('\n', Enumerable.Range(1, 20).Select(i => "l" + i));
        var after = before.Replace("l10", "ten");
        var diff = CatalogEditDiff.Lines(before, after);
        Assert.Multiple(() =>
        {
            Assert.That(diff, Does.Contain("- l10").And.Contain("+ ten").And.Contain("  l8").And.Not.Contain("l3"));
            Assert.That(CatalogEditDiff.Lines(string.Join('\n', Enumerable.Range(0, 3000)), "x"), Does.Contain("too long"));
        });
    }

    [Test]
    public void IsEdited_IgnoresFilesTheServerDoesNotStore()
    {
        var original = new[] { ("automaton.json", "{}"), (".automatonignore", "# t\ntest/\n"), ("AGENTS.md", "guide"), ("test/a.js", "x"), ("index.html", "hi") };
        Assert.Multiple(() =>
        {
            Assert.That(AppCatalogUpdateService.IsEdited(Archive(original), Source, Folder(("automaton.json", "{}"), (".automatonignore", "# t\n"), ("index.html", "hi"))), Is.False);
            Assert.That(AppCatalogUpdateService.IsEdited(Archive(original), Source, Folder(("automaton.json", "{}"), (".automatonignore", "# t\n"))), Is.True);
        });
    }

    [Test]
    public void IsEdited_IgnoresAutomatonFoldersAtAnyDepth()
    {
        var original = new[] { ("automaton.json", "{}"), (".automatonignore", "!deploy/.automaton/\n"), (".automaton/a.json", "x"), ("deploy/.automaton/environment.json", "x"), ("deploy/run.sh", "x") };
        Assert.That(AppCatalogUpdateService.IsEdited(Archive(original), Source, Folder(("automaton.json", "{}"), (".automatonignore", ""), ("deploy/run.sh", "x"))), Is.False);
        Assert.That(AppCatalogUpdateService.IsEdited(Archive(original), Source, Folder(("automaton.json", "{}"), (".automatonignore", ""))), Is.True);
    }

    [Test]
    public void IsEdited_CountsAMissingFileThatANegatedIgnoreLineKeeps()
    {
        var original = new[] { ("automaton.json", "{}"), (".automatonignore", "src/\n!src/server.js\n"), ("src/server.js", "x"), ("src/other.js", "y") };
        Assert.That(AppCatalogUpdateService.IsEdited(Archive(original), Source, Folder(("automaton.json", "{}"), (".automatonignore", "src/\n"))), Is.True);
        Assert.That(AppCatalogUpdateService.IsEdited(Archive(original), Source, Folder(("automaton.json", "{}"), (".automatonignore", "src/\n"), ("src/server.js", "x"))), Is.False);
    }

    [Test]
    public void IsEdited_IgnoresFieldsTheServerWrites_ButNotRealEdits()
    {
        var original = new[] { ("automaton.json", "{\"name\":\"Tool\",\"application\":{\"kind\":\"web\"}}"), ("index.html", "hi") };
        var published = ("automaton.json", "{\"appId\":\"x\",\"name\":\"Mine\",\"slug\":\"mine\",\"application\":{\"kind\":\"web\"}}");
        var codeEdit = ("automaton.json", "{\"name\":\"Tool\",\"application\":{\"kind\":\"static\"}}");
        var installed = ("automaton.json", "{\"appId\":\"x\",\"name\":\"apps-e2e\",\"slug\":\"tool\",\"environment\":{},\"useShell\":false,\"singlePageApp\":false,\"application\":{\"kind\":\"web\"}}");
        var enabled = ("automaton.json", "{\"name\":\"Tool\",\"useShell\":true,\"application\":{\"kind\":\"web\"}}");
        Assert.Multiple(() =>
        {
            Assert.That(AppCatalogUpdateService.IsEdited(Archive(original), Source, Folder(installed, ("index.html", "hi"))), Is.False);
            Assert.That(AppCatalogUpdateService.IsEdited(Archive(original), Source, Folder(enabled, ("index.html", "hi"))), Is.True);
            Assert.That(AppCatalogUpdateService.IsEdited(Archive(original), Source, Folder(published, ("index.html", "hi"), (".automatonignore", "bin/"))), Is.False);
            Assert.That(AppCatalogUpdateService.IsEdited(Archive(original), Source, Folder(codeEdit, ("index.html", "hi"))), Is.True);
            Assert.That(AppCatalogUpdateService.IsEdited(Archive(original), Source, Folder(published, ("index.html", "changed"))), Is.True);
        });
    }

    [Test]
    public void KeepServerWrittenFiles_CarriesNameSlugAndIgnoreFileIntoTheNewVersion()
    {
        var old = Folder(("automaton.json", "{\"appId\":\"x\",\"name\":\"Mine\",\"slug\":\"mine\",\"application\":{\"kind\":\"web\"}}"), (".automatonignore", "bin/"));
        var staging = Folder(("automaton.json", "{\"name\":\"Tool\",\"application\":{\"kind\":\"static\"}}"));
        AppCatalogUpdateService.KeepServerWrittenFiles(old, staging);
        var merged = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(staging, "automaton.json")))!;
        Assert.Multiple(() =>
        {
            Assert.That((string?)merged["slug"], Is.EqualTo("mine"));
            Assert.That((string?)merged["name"], Is.EqualTo("Mine"));
            Assert.That((string?)merged["appId"], Is.EqualTo("x"));
            Assert.That((string?)merged["application"]!["kind"], Is.EqualTo("static"));
            Assert.That(File.ReadAllText(Path.Combine(staging, ".automatonignore")), Is.EqualTo("bin/"));
        });
    }

    [Test]
    public void Added_ListsOnlyNamesTheNewVersionAdds() =>
        Assert.That(AppCatalogUpdateService.Added(["A", "B"], ["B", "C"]), Is.EqualTo(new[] { "C" }));

    [Test]
    public void Backfill_OnlyTouchesAppsWithNoRecordedSource()
    {
        Assert.Multiple(() =>
        {
            Assert.That(AppCatalogBackfillService.IsCandidate(null, null, null), Is.True);
            Assert.That(AppCatalogBackfillService.IsCandidate("", "", ""), Is.True);
            Assert.That(AppCatalogBackfillService.IsCandidate("owner/repo", "tool", new string('a', 40)), Is.False);
            Assert.That(AppCatalogBackfillService.IsCandidate("owner/repo", null, null), Is.False);
        });
    }

    [Test]
    public void Backfill_NeedsTheCatalogFilesOnDisk_NotJustTheName()
    {
        var catalog = new[] { ("automaton.json", "{}"), ("index.html", "hi"), ("run.js", "x"), ("README.md", "r") };
        Assert.Multiple(() =>
        {
            Assert.That(AppCatalogBackfillService.SharesFiles(Archive(catalog), Source, Folder(catalog)), Is.True);
            Assert.That(AppCatalogBackfillService.SharesFiles(Archive(catalog), Source, Folder(("automaton.json", "{\"x\":1}"), ("index.html", "edited"))), Is.True);
            Assert.That(AppCatalogBackfillService.SharesFiles(Archive(catalog), Source, Folder(("index.html", "hi"), ("run.js", "x"), ("README.md", "r"))), Is.False);
            Assert.That(AppCatalogBackfillService.SharesFiles(Archive(catalog), Source, Folder(("automaton.json", "{}"), ("notes.txt", "mine"))), Is.False);
        });
    }

    [Test]
    public void Backfill_MatchesAnOlderOrRenamedCatalogName()
    {
        Assert.Multiple(() =>
        {
            Assert.That(AppCatalogBackfillService.NameMatches("Automaton Off-site Backup", "Off-site Backup"), Is.True);
            Assert.That(AppCatalogBackfillService.NameMatches("off-site backup", "Off-site Backup"), Is.True);
            Assert.That(AppCatalogBackfillService.NameMatches("My notes", "Off-site Backup"), Is.False);
            Assert.That(AppCatalogBackfillService.NameMatches("", "Off-site Backup"), Is.False);
        });
    }

    [Test]
    public void Backfill_ReadsTheNameFromTheAppsOwnManifest_AndIgnoresBadOnes()
    {
        Assert.Multiple(() =>
        {
            Assert.That(AppCatalogBackfillService.ManifestName(Folder(("automaton.json", "{\"name\":\"Off-site Backup\"}"))), Is.EqualTo("Off-site Backup"));
            Assert.That(AppCatalogBackfillService.ManifestName(Folder(("automaton.json", "not json"))), Is.Null);
            Assert.That(AppCatalogBackfillService.ManifestName(Folder(("automaton.json", "[1]"))), Is.Null);
            Assert.That(AppCatalogBackfillService.ManifestName(Folder(("automaton.json", "{\"name\":5}"))), Is.Null);
            Assert.That(AppCatalogBackfillService.ManifestName(Folder(("index.html", "x"))), Is.Null);
        });
    }
}
