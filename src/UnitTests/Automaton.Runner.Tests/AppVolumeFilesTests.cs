using System.Diagnostics;
using Automaton.Runner.Console.Services;
using NUnit.Framework;

namespace Automaton.Runner.Tests;

[TestFixture]
[Platform("Linux")]
public sealed class AppVolumeFilesTests
{
    private string temp = null!;
    private string volume = null!;
    private AppVolumeFiles files = null!;

    [SetUp]
    public void SetUp()
    {
        temp = Path.Combine(Path.GetTempPath(), "volume-files-" + Guid.NewGuid().ToString("N"));
        volume = Path.Combine(temp, "volume");
        Directory.CreateDirectory(Path.Combine(volume, "images"));
        File.WriteAllText(Path.Combine(volume, "config.json"), "{}");
        File.WriteAllText(Path.Combine(volume, "images", "a.png"), "png");
        File.WriteAllText(Path.Combine(temp, "secret.txt"), "outside");
        Directory.CreateDirectory(Path.Combine(temp, "outside-dir"));
        File.CreateSymbolicLink(Path.Combine(volume, "escape-file"), Path.Combine(temp, "secret.txt"));
        File.CreateSymbolicLink(Path.Combine(volume, "escape-dir"), Path.Combine(temp, "outside-dir"));
        File.CreateSymbolicLink(Path.Combine(volume, "inside"), Path.Combine(volume, "images"));
        files = new AppVolumeFiles(RunScriptAsync);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(temp, recursive: true);

    private async Task<int> RunScriptAsync(string name, string op, string path, long? max, Stream output, CancellationToken token)
    {
        var info = new ProcessStartInfo("sh") { RedirectStandardOutput = true };
        foreach (var argument in new[] { "-c", AppVolumeFiles.Script, "sh", volume, op, path, max?.ToString() ?? "" })
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        await process.StandardOutput.BaseStream.CopyToAsync(output, token);
        await process.WaitForExitAsync(token);
        return process.ExitCode;
    }

    [Test]
    public async Task List_ShowsTheVolumeRoot_WithATotalAndKinds()
    {
        var listing = await files.ListAsync("v", "", default);

        Assert.That(listing!.TotalBytes, Is.GreaterThan(0));
        Assert.That(listing.Entries.Single(e => e.Name == "images").Kind, Is.EqualTo("folder"));
        Assert.That(listing.Entries.Single(e => e.Name == "config.json"), Has.Property("Size").EqualTo(2).And.Property("Kind").EqualTo("file"));
        Assert.That(listing.Entries.Single(e => e.Name == "escape-file").Kind, Is.EqualTo("link"));
    }

    [Test]
    public async Task List_OpensASubfolder_AndAFolderLinkThatStaysInside()
    {
        Assert.That((await files.ListAsync("v", "images", default))!.Entries.Single().Name, Is.EqualTo("a.png"));
        Assert.That((await files.ListAsync("v", "inside", default))!.Entries.Single().Name, Is.EqualTo("a.png"));
    }

    [Test]
    public async Task ReadingAFile_ReturnsItsBytes_AndHonoursTheLimit()
    {
        using var all = new MemoryStream();
        using var some = new MemoryStream();

        Assert.That(await files.ReadAsync("v", "images/a.png", null, all, default), Is.True);
        Assert.That(await files.ReadAsync("v", "images/a.png", 2, some, default), Is.True);

        Assert.That(all.ToArray(), Is.EqualTo("png"u8.ToArray()));
        Assert.That(some.ToArray(), Is.EqualTo("pn"u8.ToArray()));
    }

    [TestCase("escape-file")]
    [TestCase("escape-dir/x")]
    [TestCase("images/../../secret.txt")]
    [TestCase("../secret.txt")]
    [TestCase("missing.txt")]
    [TestCase("images")]
    public async Task ReadingOutsideTheVolume_OrAFolder_IsRefused(string path)
    {
        using var output = new MemoryStream();

        Assert.That(await files.ReadAsync("v", path, null, output, default), Is.False);
        Assert.That(output.Length, Is.Zero);
    }

    [TestCase("escape-dir")]
    [TestCase("../outside-dir")]
    [TestCase("config.json")]
    public async Task ListingOutsideTheVolume_OrAFile_IsRefused(string path)
        => Assert.That(await files.ListAsync("v", path, default), Is.Null);

    [TestCase("", true)]
    [TestCase("a/b.txt", true)]
    [TestCase("../a", false)]
    [TestCase("a/../b", false)]
    [TestCase("/etc", false)]
    [TestCase("a\\b", false)]
    public void IsSafeRelativePath_KeepsToRelativePaths(string path, bool safe)
        => Assert.That(AppVolumeFiles.IsSafeRelativePath(path), Is.EqualTo(safe));
}
