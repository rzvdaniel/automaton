using System.Diagnostics;
using Automaton.Core.Models;

namespace Automaton.Runner.Console.Services;

/// <summary>
/// Reads host figures from the Runner container (/proc is host-wide), the Docker API on the mounted socket, and a
/// short-lived read-only helper container for the few host files the Runner cannot see. Nothing here is exposed to apps.
/// </summary>
public sealed class HostHealthCollector(AppDiskMeasurer appDisk)
{
    private readonly CrashLoopReader crashLoops = new();
    private const string DockerSocket = "/var/run/docker.sock";
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(60);

    private const string HelperScript =
        "echo '[os]'; cat /host/os-release 2>/dev/null; " +
        "if [ -e /host/reboot-required ]; then echo '[reboot]'; stat -c %Y /host/reboot-required; fi; " +
        "echo '[disks]'; " +
        "for d in root docker; do [ -d /host/$d ] && echo \"$d $(stat -c %d /host/$d) $(stat -f -c '%S %b %a' /host/$d)\"; done; true";

    public async Task<MachineHostHealth> CollectAsync(CancellationToken token)
    {
        var (cpus, cpuPercent) = await ReadCpuAsync(token);
        var load = HostHealthParsers.ParseLoad(Read("/proc/loadavg"));
        var memory = HostHealthParsers.ParseMemory(Read("/proc/meminfo"));
        var disk = ReadDisk();
        var (docker, dockerApps, apps) = await ReadDockerAsync(token);
        var dockerRoot = HostHealthParsers.ParseDockerRoot(await DockerInfoAsync(token));
        var sections = await ReadHostFilesAsync(dockerRoot, token);
        var files = HostFiles.From(sections, await ReadUpdateCountsAsync(token));
        var disks = HostHealthParsers.ParseDisks(sections.GetValueOrDefault("disks"), dockerRoot);
        var fail2Ban = await Fail2BanReader.ReadAsync(Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_IMAGE"), token);
        var hostSecurity = await HostSecurityReader.ReadAsync(Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_IMAGE"), token);

        return new MachineHostHealth(
            DateTime.UtcNow, files.OsName, files.OsVersion, HostHealthParsers.ParseUptimeSeconds(Read("/proc/uptime")),
            cpus, cpuPercent, load?.Load1, load?.Load5, load?.Load15, memory?.Total, memory?.Available,
            disk?.Total, disk?.Available, docker?.Images, docker?.Containers, docker?.Volumes, docker?.BuildCache,
            files.Pending, files.Security, files.RebootRequired, files.RebootSince,
            typeof(HostHealthCollector).Assembly.GetName().Version?.ToString(), dockerApps?.UnusedImages, apps, fail2Ban, disks, hostSecurity,
            await crashLoops.ReadAsync(token));
    }

    private async Task<(
        (long Images, long Containers, long Volumes, long BuildCache)? Totals,
        (Dictionary<Guid, (long Container, long Image)> Apps, long UnusedImages)? Apps,
        IReadOnlyList<AppDiskUsage> Disk)> ReadDockerAsync(CancellationToken token)
    {
        var json = await DockerDiskUsageAsync(token);
        var perApp = HostHealthParsers.ParseDockerAppUsage(json);
        return (HostHealthParsers.ParseDockerDiskUsage(json), perApp, appDisk.Measure(perApp?.Apps, await ReadAppStatsAsync(json, token)));
    }

    private const int MaximumStatsContainers = 100;

    // Docker samples CPU for about a second per call, so the containers are read in parallel; an app sums its containers.
    private static async Task<Dictionary<Guid, (double? Cpu, long? Memory)>?> ReadAppStatsAsync(string? dockerJson, CancellationToken token)
    {
        if (dockerJson is null) return null;
        var running = HostHealthParsers.ParseRunningAppContainers(dockerJson).Take(MaximumStatsContainers).ToArray();
        using var gate = new SemaphoreSlim(8);
        var samples = await Task.WhenAll(running.Select(async item =>
        {
            await gate.WaitAsync(token);
            try
            {
                var result = await RunAsync("curl", ["--silent", "--fail", "--max-time", "10", "--unix-socket", DockerSocket,
                    $"http://localhost/containers/{Uri.EscapeDataString(item.ContainerId)}/stats?stream=false"], token);
                return (item.AppId, Stats: result?.ExitCode == 0 ? HostHealthParsers.ParseContainerStats(result.Output) : (Cpu: (double?)null, Memory: (long?)null));
            }
            finally { gate.Release(); }
        }));
        return samples.GroupBy(sample => sample.AppId).ToDictionary(group => group.Key, group => (
            group.Any(s => s.Stats.Cpu is not null) ? group.Sum(s => s.Stats.Cpu ?? 0) : (double?)null,
            group.Any(s => s.Stats.Memory is not null) ? group.Sum(s => s.Stats.Memory ?? 0) : (long?)null));
    }

    private static async Task<(int? Cpus, double? Percent)> ReadCpuAsync(CancellationToken token)
    {
        var first = HostHealthParsers.ParseCpuStat(Read("/proc/stat"));
        await Task.Delay(TimeSpan.FromSeconds(1), token);
        var second = HostHealthParsers.ParseCpuStat(Read("/proc/stat"));
        if (second is not { } after) return (null, null);
        return (after.Cpus, first is { } before ? HostHealthParsers.CpuPercent(before, after) : null);
    }

    private sealed record HostFiles(
        string? OsName, string? OsVersion, int? Pending, int? Security, bool? RebootRequired, DateTime? RebootSince)
    {
        public static HostFiles From(Dictionary<string, string> sections, (int? Pending, int? Security) updates)
        {
            var (name, version) = HostHealthParsers.ParseOsRelease(sections.GetValueOrDefault("os"));
            DateTime? since = long.TryParse(sections.GetValueOrDefault("reboot")?.Trim(), out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime : null;
            // The helper container only ran when the os section exists; otherwise "restart required" is unknown.
            return new(name, version, updates.Pending, updates.Security, sections.ContainsKey("os") ? sections.ContainsKey("reboot") : null, since);
        }
    }

    private static string? Read(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    private static (long Total, long Available)? ReadDisk()
    {
        foreach (var path in new[] { "/automaton/storage", "/" })
        {
            try
            {
                var volume = new DriveInfo(path);
                if (volume.IsReady && volume.TotalSize > 0) return (volume.TotalSize, volume.AvailableFreeSpace);
            }
            catch (Exception exception) when (exception is IOException or ArgumentException) { }
        }
        return null;
    }

    private static async Task<string?> DockerInfoAsync(CancellationToken token)
    {
        var result = await RunAsync("curl", ["--silent", "--fail", "--max-time", "10", "--unix-socket", DockerSocket, "http://localhost/info"], token);
        return result?.ExitCode == 0 ? result.Output : null;
    }

    private static async Task<string?> DockerDiskUsageAsync(CancellationToken token)
    {
        var result = await RunAsync("curl",
            ["--silent", "--fail", "--max-time", "50", "--unix-socket", DockerSocket, "http://localhost/system/df"], token);
        return result?.ExitCode == 0 ? result.Output : null;
    }

    // Each attempt mounts fewer host paths: docker refuses a bind mount whose source is missing (no reboot-required file
    // when no restart is pending).
    private static async Task<Dictionary<string, string>> ReadHostFilesAsync(string? dockerRoot, CancellationToken token)
    {
        var image = Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_IMAGE");
        if (string.IsNullOrWhiteSpace(image)) return [];
        var os = ("/etc/os-release", "/host/os-release");
        var reboot = ("/run/reboot-required", "/host/reboot-required");
        var root = ("/", "/host/root");
        (string Source, string Target)[][] attempts = dockerRoot is null
            ? [[os, reboot, root], [os, root], [os]]
            : [[os, reboot, root, (dockerRoot, "/host/docker")], [os, root, (dockerRoot, "/host/docker")], [os, root], [os]];
        foreach (var mounts in attempts)
        {
            var args = new List<string>
            {
                "run", "--rm", "--network", "none", "--read-only", "--cap-drop", "ALL", "--user", "65534:65534",
                "--security-opt", "no-new-privileges", "--pull", "never", "--entrypoint", "sh"
            };
            foreach (var (source, target) in mounts)
                args.AddRange(["--mount", $"type=bind,source={source},target={target},readonly"]);
            args.AddRange([image, "-c", HelperScript]);
            var result = await RunAsync("docker", args, token);
            if (result?.ExitCode == 0) return HostHealthParsers.SplitSections(result.Output);
        }
        return [];
    }

    // Asks apt on the host (apt-check works as a normal user and reads the lists apt-daily.timer refreshes) instead of the
    // update-notifier summary file Ubuntu rewrites root-only. apt-check prints "all;security" on stderr.
    private const string UpdateCountScript = "/usr/lib/update-notifier/apt-check 2>&1 || apt list --upgradable 2>/dev/null";

    private static async Task<(int? Pending, int? Security)> ReadUpdateCountsAsync(CancellationToken token)
    {
        var image = Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_IMAGE");
        if (string.IsNullOrWhiteSpace(image)) return (null, null);
        var result = await RunAsync("docker", HostCleanupService.HostCommand(image, "sh", "-c", UpdateCountScript), token);
        return result?.ExitCode == 0 ? HostHealthParsers.ParseUpdateCounts(result.Output) : (null, null);
    }

    internal static async Task<string?> DockerGetAsync(string path, CancellationToken token)
    {
        var result = await RunAsync("curl", ["--silent", "--fail", "--max-time", "10", "--unix-socket", DockerSocket, "-g", "http://localhost" + path], token);
        return result?.ExitCode == 0 ? result.Output : null;
    }

    internal sealed record CommandResult(int ExitCode, string Output);

    internal static async Task<CommandResult?> RunAsync(string file, IEnumerable<string> arguments, CancellationToken token)
    {
        var info = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(CommandTimeout);
        try
        {
            using var process = Process.Start(info);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            _ = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return new CommandResult(process.ExitCode, await output);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }
}
