using System.IO.Compression;
using Automaton.Core.Models;

namespace Automaton.Cli.Services;

internal static class DeployPackageSizeCheck
{
    private const int LargestEntryCount = 5;

    public static void EnsureWithinLimit(Stream zip, long maximumBytes = DeployPackageLimits.MaximumUploadBytes)
    {
        if (!zip.CanSeek || zip.Length <= maximumBytes) return;

        var start = zip.Position;
        var largest = ReadLargestEntries(zip);
        zip.Position = start;
        var message = $"The deploy package is {ToMiB(zip.Length)} MiB; the server accepts at most {ToMiB(maximumBytes)} MiB.";
        if (largest.Length > 0)
            message += " Largest files in the package: " + string.Join(", ", largest) + ".";
        throw new InvalidOperationException(message);
    }

    private static string[] ReadLargestEntries(Stream zip)
    {
        try
        {
            using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
            return archive.Entries
                .Where(entry => !string.IsNullOrEmpty(entry.Name))
                .OrderByDescending(entry => entry.CompressedLength)
                .Take(LargestEntryCount)
                .Select(entry => $"{entry.FullName} ({ToMiB(entry.CompressedLength)} MiB)")
                .ToArray();
        }
        catch (InvalidDataException)
        {
            return [];
        }
    }

    private static string ToMiB(long bytes) => (bytes / 1_048_576.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
}
