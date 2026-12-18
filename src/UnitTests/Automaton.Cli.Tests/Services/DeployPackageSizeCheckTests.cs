using System.IO.Compression;
using Automaton.Cli.Services;
using NUnit.Framework;

namespace Automaton.Cli.Tests.Services;

[TestFixture]
public class DeployPackageSizeCheckTests
{
    private static MemoryStream Zip()
    {
        var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = 0; i < 7; i++)
            {
                var entry = archive.CreateEntry($"file{i}.bin", CompressionLevel.NoCompression);
                using var s = entry.Open();
                s.Write(new byte[(i + 1) * 1024]);
            }
        }
        ms.Position = 0;
        return ms;
    }

    [Test]
    public void Package_over_limit_fails_with_sizes_and_five_largest_entries()
    {
        using var zip = Zip();
        var ex = Assert.Throws<InvalidOperationException>(() => DeployPackageSizeCheck.EnsureWithinLimit(zip, 1024))!;
        Assert.That(ex.Message, Does.Contain("the server accepts at most"));
        Assert.That(ex.Message, Does.Contain("file6.bin"));
        Assert.That(ex.Message, Does.Contain("file2.bin"));
        Assert.That(ex.Message, Does.Not.Contain("file1.bin"));
        Assert.That(zip.Position, Is.EqualTo(0));
    }

    [Test]
    public void Package_within_limit_passes()
    {
        using var zip = Zip();
        DeployPackageSizeCheck.EnsureWithinLimit(zip);
    }

    [Test]
    public void Limit_is_shared_with_the_server()
        => Assert.That(Automaton.Core.Models.DeployPackageLimits.MaximumUploadBytes, Is.EqualTo(50L * 1024 * 1024));
}
