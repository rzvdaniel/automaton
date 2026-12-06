using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Automaton.Core.Models;
using Microsoft.Extensions.Options;

namespace Automaton.Runner.Console.Services;

public sealed record AppVolumeEntry(string Name, string Kind, long? Size, DateTimeOffset? Modified);

public sealed record AppVolumeListing(long? TotalBytes, IReadOnlyList<AppVolumeEntry> Entries);

/// <summary>
/// Reads one app data volume read-only. The volume is mounted into a short-lived helper container with no network, and a
/// small shell script resolves every path inside the mount, so a path or symlink that leaves the volume is refused.
/// </summary>
public sealed class AppVolumeFiles
{
    public const int NotFound = 3;

    internal const string Script = """
        root=$(readlink -f -- "$1") || exit 2
        op=$2; rel=$3
        target=$(readlink -f -- "$root/$rel") || exit 3
        case "$target" in "$root"|"$root"/*) ;; *) exit 3 ;; esac
        case "$op" in
          list)
            [ -d "$target" ] || exit 3
            cd "$target" || exit 3
            if [ -z "$rel" ]; then echo "total	$(du -sk "$root" 2>/dev/null | cut -f1)"; fi
            for f in .[!.]* ..?* *; do
              [ -e "./$f" ] || [ -L "./$f" ] || continue
              stat -c '%F|%s|%Y|%n' -- "./$f"
            done ;;
          read)
            [ -f "$target" ] || exit 3
            if [ -n "$4" ]; then head -c "$4" -- "$target"; else cat -- "$target"; fi ;;
          *) exit 2 ;;
        esac
        """;

    private readonly Func<string, string, string, long?, Stream, CancellationToken, Task<int>> run;

    public AppVolumeFiles(IOptions<MachineStaticServingOptions> options)
        : this(new DockerVolumeRunner(options.Value.Image).RunAsync) { }

    internal AppVolumeFiles(Func<string, string, string, long?, Stream, CancellationToken, Task<int>> run) => this.run = run;

    public static bool IsSafeRelativePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return true;
        if (path.Length > 1024 || path.StartsWith('/') || path.Contains('\\') || path.Any(char.IsControl)) return false;
        return path.Split('/').All(segment => segment != "..");
    }

    /// <summary>Null when the path is not a folder inside the volume.</summary>
    public async Task<AppVolumeListing?> ListAsync(string volume, string path, CancellationToken token)
    {
        using var output = new MemoryStream();
        if (await run(volume, "list", path, null, output, token) != 0) return null;
        long? total = null;
        var entries = new List<AppVolumeEntry>();
        foreach (var line in System.Text.Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("total\t", StringComparison.Ordinal))
            {
                if (long.TryParse(line.AsSpan(6), CultureInfo.InvariantCulture, out var kilobytes)) total = kilobytes * 1024;
                continue;
            }
            var parts = line.Split('|', 4);
            if (parts.Length < 4 || !long.TryParse(parts[1], CultureInfo.InvariantCulture, out var size)
                || !long.TryParse(parts[2], CultureInfo.InvariantCulture, out var seconds)) continue;
            var name = parts[3].StartsWith("./", StringComparison.Ordinal) ? parts[3][2..] : parts[3];
            var kind = parts[0] switch { "directory" => "folder", "symbolic link" => "link", _ => "file" };
            entries.Add(new(name, kind, kind == "file" ? size : null, DateTimeOffset.FromUnixTimeSeconds(seconds)));
        }
        return new(total, entries);
    }

    /// <summary>Writes the file to <paramref name="destination"/>; false when the path is not a file inside the volume.</summary>
    public async Task<bool> ReadAsync(string volume, string path, long? maxBytes, Stream destination, CancellationToken token)
        => await run(volume, "read", path, maxBytes, destination, token) == 0;

    private sealed class DockerVolumeRunner(string helperImage)
    {
        public async Task<int> RunAsync(string volume, string op, string path, long? max, Stream output, CancellationToken token)
        {
            var info = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[]
            {
                "run", "--rm", "--network", "none", "--read-only", "--cap-drop", "ALL", "--cap-add", "DAC_READ_OVERRIDE",
                "--security-opt", "no-new-privileges", "--memory", "128m", "--pids-limit", "64",
                "--mount", $"type=volume,source={volume},target=/data,readonly", "--entrypoint", "sh", helperImage,
                "-c", Script, "sh", "/data", op, path, max?.ToString(CultureInfo.InvariantCulture) ?? ""
            }) info.ArgumentList.Add(argument);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Docker could not be started.");
            using var registration = token.Register(() => { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } });
            _ = process.StandardError.ReadToEndAsync(CancellationToken.None);
            await process.StandardOutput.BaseStream.CopyToAsync(output, token);
            await process.WaitForExitAsync(token);
            return process.ExitCode;
        }
    }
}
