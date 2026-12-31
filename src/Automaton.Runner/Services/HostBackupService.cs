using System.Diagnostics;
using System.Text.Json;
using Automaton.Core.Models;
using Microsoft.Extensions.Logging;

namespace Automaton.Runner.Console.Services;

/// <summary>
/// Backs up this machine's apps (<c>host-backup</c>): each app's data folder and Compose volumes, found by their app labels, go into a
/// local restic repository; the app is paused only for that copy. When storage is sent, that same local snapshot is copied to the bucket
/// after the app resumes. restic runs as a short-lived pinned container that mounts only the app's data (read-only) and the local
/// repository; storage access and the repository password reach it through its environment only, never an argument or a file.
/// </summary>
internal sealed partial class HostBackupService(RunnerWorkspaceService workspace, HostBackupService.DockerRunner? docker = null, Func<string, long>? freeSpace = null, Func<string, string>? hostPath = null, ILogger<HostBackupService>? logger = null)
{
    internal delegate Task<(int ExitCode, string Output, string Error)> DockerRunner(
        IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, CancellationToken token);

    internal const string ResticImage = "docker.io/restic/restic:0.18.1@sha256:39d9072fb5651c80d75c7a811612eb60b4c06b32ffe87c2e9f3c7222e1797e76";
    internal const string FromRepository = "/repository";
    internal const string DrillTarget = "/drill";
    internal const string SourceData = "/source/data";
    internal const string SourceVolumes = "/source/volumes";
    internal const long SpareBytes = 1L << 30;
    private const string AppLabel = "com.automaton.app-id";
    private const string VolumeLabel = "com.automaton.resource=compose-app-volume";

    private readonly DockerRunner run = StoppingOnCancel(docker ?? RunDockerAsync, logger);
    private readonly SemaphoreSlim alone = new(1, 1);
    private readonly Func<string, string> mapPath = hostPath ?? DockerContainerRuntime.MapHostPath;
    private readonly Func<string, long> free = freeSpace ?? FreeBytes;
    private readonly bool resolveWorkspaceVolume = hostPath is null;
    internal (string Name, string Destination)? WorkspaceVolume { get => workspaceVolume; set => workspaceVolume = value; }
    private (string Name, string Destination)? workspaceVolume;

    internal sealed record AppSources(Guid AppId, string? DataFolder, IReadOnlyList<string> Volumes);

    public Task<HostBackupResult> RunAsync(HostBackupRequest request, CancellationToken token) => AloneAsync(() => BackUpAsync(request, token), token);

    /// <summary>A restore finishes also after its caller has gone, so the next command must wait for it.</summary>
    private async Task<T> AloneAsync<T>(Func<Task<T>> work, CancellationToken token)
    {
        await alone.WaitAsync(token);
        try { return await work(); }
        finally { alone.Release(); }
    }

    private async Task<HostBackupResult> BackUpAsync(HostBackupRequest request, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(request.RepositoryPassword)) throw new InvalidDataException("The repository password is empty.");
        if (request.Keep is < 1 or > 365) throw new InvalidDataException("Keep between 1 and 365 backups.");
        var started = Stopwatch.StartNew();
        var errors = new List<string>();
        var added = 0L;
        var apps = 0;
        var localRepository = Path.Combine(workspace.WorkspaceRoot, "backups", "restic");
        Directory.CreateDirectory(localRepository);
        await FindWorkspaceVolumeAsync(token);
        var environment = Environment(request);
        await ClearLocksAsync(localRepository, request.RepositoryPassword, token);
        foreach (var app in await FindAppsAsync(token))
        {
            var needed = app.DataFolder is null ? 0 : DirectoryBytes(app.DataFolder);
            if (free(localRepository) < needed + SpareBytes)
            {
                errors.Add($"Skipped app {app.AppId:D}: not enough free disk space for its backup on this machine.");
                continue;
            }
            try
            {
                added += await BackUpAppAsync(app, request, localRepository, environment, token);
                apps++;
            }
            catch (Exception exception) when (exception is InvalidOperationException)
            {
                errors.Add($"App {app.AppId:D}: {exception.Message}");
            }
        }
        return new(apps, added, (int)started.Elapsed.TotalSeconds, errors);
    }

    private async Task<long> BackUpAppAsync(AppSources app, HostBackupRequest request, string localRepository,
        IReadOnlyDictionary<string, string> environment, CancellationToken token)
    {
        var local = environment.Where(pair => pair.Key == "RESTIC_PASSWORD").ToDictionary();
        await SettleAsync(app.AppId, token);
        var containers = await ListContainersAsync(app.AppId, token);
        if (containers.Count == 0 && Recall(app.AppId) is { } cutOff) throw new InvalidOperationException("Not backed up. " + CutOffMessage(cutOff));
        // Only what runs now: a container its owner paused by hand must stay paused if the Runner ends here.
        Remember(new(app.AppId, Stopped: false, await ListContainersAsync(app.AppId, token, state: "running")));
        var paused = new List<string>();
        Exception? failure = null;
        long added = 0;
        try
        {
            foreach (var id in containers)
            {
                var pause = await run(["pause", id], local, CancellationToken.None);
                if (pause.ExitCode != 0) throw new InvalidOperationException("Could not pause the app for its backup: " + Tail(pause.Error));
                paused.Add(id);
                token.ThrowIfCancellationRequested();
            }
            added = await BackUpLocalAsync(app, localRepository, local, token);
        }
        catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException) { failure = exception; }
        var notResumed = new List<string>();
        foreach (var id in paused)
        {
            var resume = await run(["unpause", id], local, CancellationToken.None);
            if (resume.ExitCode != 0) notResumed.Add(Tail(resume.Error));
        }
        if (notResumed.Count > 0)
            throw new InvalidOperationException("Could not resume the app after its backup: " + string.Join("; ", notResumed) + (failure is null ? "" : " (" + failure.Message + ")"));
        Forget(app.AppId);
        if (failure is not null) throw failure;
        await ForgetAsync(app, localRepository, localRepository, request.Keep, local, token, Tag(app));
        if (request.Storage is { } storage)
        {
            var bucket = $"s3:{storage.Endpoint.TrimEnd('/')}/{storage.Bucket}/runner-{request.RunnerId:N}";
            await CopyToBucketAsync(app, bucket, localRepository, environment, token);
            await ForgetAsync(app, bucket, localRepository, request.Keep, environment, token, Tag(app));
        }
        return added;
    }

    private async Task ForgetAsync(AppSources app, string repository, string localRepository, int keep, IReadOnlyDictionary<string, string> environment, CancellationToken token, string tag)
    {
        var forget = await run(ResticArguments(repository, app, localRepository, environment, ["forget", "--tag", tag, "--group-by", "tags", "--keep-last", keep.ToString(), "--prune"], withSources: false, local: repository == localRepository), environment, token);
        if (forget.ExitCode != 0) throw new InvalidOperationException("Cleaning up old backups failed: " + Tail(forget.Error));
    }

    private async Task<long> BackUpLocalAsync(AppSources app, string localRepository, IReadOnlyDictionary<string, string> environment, CancellationToken token)
        => (await SnapshotLocalAsync(app, localRepository, environment, Tag(app), token)).Added;

    private async Task<(long Added, string Snapshot)> SnapshotLocalAsync(AppSources app, string localRepository, IReadOnlyDictionary<string, string> environment, string tag, CancellationToken token)
    {
        var check = await run(ResticArguments(localRepository, app, localRepository, environment, ["cat", "config"], withSources: false, local: true), environment, token);
        if (check.ExitCode != 0)
        {
            var init = await run(ResticArguments(localRepository, app, localRepository, environment, ["init"], withSources: false, local: true), environment, token);
            if (init.ExitCode != 0) throw new InvalidOperationException("Could not open or create the backup repository: " + Tail(init.Error));
        }
        var backup = await run(ResticArguments(localRepository, app, localRepository, environment, ["backup", "--json", "--tag", tag, .. Paths(app)], withSources: true, local: true), environment, token);
        if (backup.ExitCode != 0) throw new InvalidOperationException("The backup failed: " + Tail(backup.Error));
        return (DataAdded(backup.Output), SnapshotId(backup.Output));
    }

    private async Task CopyToBucketAsync(AppSources app, string bucket, string localRepository, IReadOnlyDictionary<string, string> environment, CancellationToken token)
    {
        var from = new Dictionary<string, string>(environment) { ["RESTIC_FROM_PASSWORD"] = environment["RESTIC_PASSWORD"] };
        var check = await run(ResticArguments(bucket, app, localRepository, from, ["cat", "config"], withSources: false, local: false), from, token);
        if (check.ExitCode != 0)
        {
            var init = await run(ResticArguments(bucket, app, localRepository, from, ["init", "--copy-chunker-params", "--from-repo", FromRepository], withSources: false, local: false), from, token);
            if (init.ExitCode != 0) throw new InvalidOperationException("Could not open or create the storage repository: " + Tail(init.Error));
        }
        // Removes only locks that restic calls stale, so one from a machine that stopped cannot block this repository for good.
        await run(ResticArguments(bucket, app, localRepository, from, ["unlock"], withSources: false, local: false), from, token);
        var copy = await run(ResticArguments(bucket, app, localRepository, from, ["copy", "--from-repo", FromRepository, "--tag", Tag(app)], withSources: false, local: false), from, token);
        if (copy.ExitCode != 0) throw new InvalidOperationException("Sending the backup to storage failed: " + Tail(copy.Error));
    }

    private IReadOnlyList<string> Paths(AppSources app)
        => [.. (app.DataFolder is null ? [] : new[] { SourceData }), .. app.Volumes.Select(name => SourceVolumes + "/" + name)];

    private IReadOnlyList<string> ResticArguments(string repository, AppSources app, string localRepository, IReadOnlyDictionary<string, string> environment,
        IReadOnlyList<string> command, bool withSources, bool local, bool writable = false, bool mountLocal = false, string? scratch = null)
    {
        var arguments = new List<string> { "run", "--rm", "--name", $"{NamePrefix}{Instance}-{Guid.NewGuid():N}" };
        if (local) arguments.AddRange(["--network", "none"]);
        foreach (var name in environment.Keys) arguments.AddRange(["-e", name]);
        var usesLocalRepository = local || mountLocal || command.Contains("--from-repo");
        if (usesLocalRepository) arguments.AddRange(PathMount(localRepository, FromRepository, readOnly: false));
        if (scratch is not null) arguments.AddRange(PathMount(scratch, DrillTarget, readOnly: false));
        if (withSources)
        {
            if (app.DataFolder is not null) arguments.AddRange(PathMount(app.DataFolder, SourceData, readOnly: !writable));
            foreach (var name in app.Volumes) arguments.AddRange(["-v", $"{name}:{SourceVolumes}/{name}{(writable ? "" : ":ro")}"]);
        }
        var target = local ? FromRepository : repository;
        arguments.AddRange(["--entrypoint", "restic", ResticImage, "-r", target, .. command]);
        return arguments;
    }

    private string[] PathMount(string path, string target, bool readOnly)
    {
        var full = Path.GetFullPath(path).Replace('\\', '/');
        if (workspaceVolume is { } volume && full.StartsWith(volume.Destination + "/", StringComparison.Ordinal) && !full.Contains(','))
        {
            var subpath = full[(volume.Destination.Length + 1)..];
            return ["--mount", $"type=volume,source={volume.Name},target={target},volume-subpath={subpath}{(readOnly ? ",readonly" : "")}"];
        }
        return ["-v", $"{mapPath(path)}:{target}{(readOnly ? ":ro" : "")}"];
    }

    /// <summary>A Runner in a container without AUTOMATON_HOST_WORKSPACE_ROOT keeps its workspace on a Docker volume (the installer's layout):
    /// restic then gets only the needed folders of that volume (volume-subpath, Docker 26+), not a host path the Runner cannot know.</summary>
    internal async Task FindWorkspaceVolumeAsync(CancellationToken token)
    {
        if (!resolveWorkspaceVolume) return;
        workspaceVolume = null;
        if (!File.Exists("/.dockerenv")
            || !string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("AUTOMATON_HOST_WORKSPACE_ROOT"))) return;
        var inspected = await run(["inspect", "--format", "{{json .Mounts}}", System.Environment.MachineName], new Dictionary<string, string>(), token);
        if (inspected.ExitCode != 0) throw new InvalidOperationException("The Runner could not look up its own storage volume: " + Tail(inspected.Error));
        try
        {
            var found = JsonSerializer.Deserialize<List<ContainerMount>>(inspected.Output, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })?
                .Where(item => item.Type == "volume" && !string.IsNullOrEmpty(item.Name) && !item.Name.Contains(',') && !string.IsNullOrEmpty(item.Destination)
                    && Path.GetFullPath(workspace.WorkspaceRoot).Replace('\\', '/').TrimEnd('/') is var root
                    && (root == item.Destination.TrimEnd('/') || root.StartsWith(item.Destination.TrimEnd('/') + "/", StringComparison.Ordinal)))
                .OrderByDescending(item => item.Destination.Length).FirstOrDefault();
            if (found is not null) workspaceVolume = (found.Name, found.Destination.TrimEnd('/'));
        }
        catch (JsonException) { }
    }

    private sealed record ContainerMount(string Type, string Name, string Destination);

    internal static string Tag(AppSources app) => "app-" + app.AppId.ToString("D");

    private static Dictionary<string, string> Environment(HostBackupRequest request) => new()
    {
        ["RESTIC_PASSWORD"] = request.RepositoryPassword,
        ["AWS_ACCESS_KEY_ID"] = request.Storage?.AccessKey ?? "",
        ["AWS_SECRET_ACCESS_KEY"] = request.Storage?.SecretKey ?? "",
        ["AWS_DEFAULT_REGION"] = request.Storage?.Region ?? ""
    };

    private async Task<IReadOnlyList<AppSources>> FindAppsAsync(CancellationToken token)
    {
        var folders = Directory.Exists(workspace.DataRoot)
            ? Directory.GetDirectories(workspace.DataRoot).Select(path => (Id: Guid.TryParse(Path.GetFileName(path), out var id) ? id : Guid.Empty, Path: path)).Where(item => item.Id != Guid.Empty).ToDictionary(item => item.Id, item => item.Path)
            : [];
        var listed = await run(["volume", "ls", "--filter", "label=" + VolumeLabel, "--format", "{{.Name}}|{{.Label \"" + AppLabel + "\"}}"], new Dictionary<string, string>(), token);
        if (listed.ExitCode != 0) throw new InvalidOperationException("Could not list the app volumes: " + Tail(listed.Error));
        var volumes = listed.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('|')).Where(parts => parts.Length == 2 && Guid.TryParse(parts[1], out _) && IsSafeName(parts[0]))
            .GroupBy(parts => Guid.Parse(parts[1])).ToDictionary(group => group.Key, group => (IReadOnlyList<string>)group.Select(parts => parts[0]).ToList());
        return folders.Keys.Union(volumes.Keys).Select(id => new AppSources(id, folders.GetValueOrDefault(id), volumes.GetValueOrDefault(id) ?? [])).ToList();
    }

    private async Task<IReadOnlyList<string>> ListContainersAsync(Guid appId, CancellationToken token, bool all = false, string? state = null)
    {
        var listed = await run(["ps", all ? "-aq" : "-q", "--filter", $"label={AppLabel}={appId:D}", .. state is null ? Array.Empty<string>() : ["--filter", "status=" + state]], new Dictionary<string, string>(), token);
        if (listed.ExitCode != 0) throw new InvalidOperationException("Could not list the app's containers to pause: " + Tail(listed.Error));
        return listed.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static bool IsSafeName(string name) => name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    internal static string SnapshotId(string output) => SummaryField(output, "snapshot_id")?.GetString() ?? "";

    internal static long DataAdded(string output) => SummaryField(output, "data_added")?.GetInt64() ?? 0;

    private static JsonElement? SummaryField(string output, string name)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Reverse())
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.TryGetProperty("message_type", out var type) && type.GetString() == "summary"
                    && document.RootElement.TryGetProperty(name, out var value)) return value.Clone();
            }
            catch (JsonException) { }
        }
        return null;
    }

    private static string Tail(string text) => text.Length <= 500 ? text.Trim() : text[^500..].Trim();

    private static long DirectoryBytes(string path)
    {
        try { return new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static long FreeBytes(string path) => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;

    internal static async Task<(int ExitCode, string Output, string Error)> RunDockerAsync(
        IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, CancellationToken token)
    {
        var info = new ProcessStartInfo("docker") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        foreach (var (key, value) in environment) info.Environment[key] = value;
        using var child = Process.Start(info) ?? throw new InvalidOperationException("Could not start docker.");
        var output = child.StandardOutput.ReadToEndAsync(token);
        var error = child.StandardError.ReadToEndAsync(token);
        try { await child.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            try { child.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        return (child.ExitCode, await output, await error);
    }

    /// <summary>Ending <c>docker run</c> leaves its container running, so a cancelled command must stop the container by name.
    /// A normal stop lets restic remove its lock from the repository.</summary>
    private static DockerRunner StoppingOnCancel(DockerRunner docker, ILogger? logger) => async (arguments, environment, token) =>
    {
        try { return await docker(arguments, environment, token); }
        catch (OperationCanceledException) when (arguments is ["run", ..])
        {
            var name = arguments[arguments.ToList().IndexOf("--name") + 1];
            var stop = await docker(["stop", name], new Dictionary<string, string>(), CancellationToken.None);
            if (stop.ExitCode != 0) logger?.LogWarning("The cancelled backup container {Container} could not be stopped: {Reason}", name, Tail(stop.Error));
            throw;
        }
    };
}
