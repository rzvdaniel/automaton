using System.Diagnostics;
using System.Text.Json;
using Automaton.Core.Models;

namespace Automaton.Runner.Console.Services;

/// <summary>
/// Backs up this machine's apps (<c>host-backup</c>): each app's data folder and Compose volumes, found by their app labels, go into a
/// local restic repository; the app is paused only for that copy. When storage is sent, that same local snapshot is copied to the bucket
/// after the app resumes. restic runs as a short-lived pinned container that mounts only the app's data (read-only) and the local
/// repository; storage access and the repository password reach it through its environment only, never an argument or a file.
/// </summary>
internal sealed partial class HostBackupService(RunnerWorkspaceService workspace, HostBackupService.DockerRunner? docker = null, Func<string, long>? freeSpace = null, Func<string, string>? hostPath = null)
{
    internal delegate Task<(int ExitCode, string Output, string Error)> DockerRunner(
        IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, CancellationToken token);

    internal const string ResticImage = "docker.io/restic/restic:0.18.1@sha256:39d9072fb5651c80d75c7a811612eb60b4c06b32ffe87c2e9f3c7222e1797e76";
    internal const string FromRepository = "/repository";
    internal const string SourceData = "/source/data";
    internal const string SourceVolumes = "/source/volumes";
    internal const long SpareBytes = 1L << 30;
    private const string AppLabel = "com.automaton.app-id";
    private const string VolumeLabel = "com.automaton.resource=compose-app-volume";

    private readonly DockerRunner run = docker ?? RunDockerAsync;
    private readonly Func<string, string> mapPath = hostPath ?? DockerContainerRuntime.MapHostPath;
    private readonly Func<string, long> free = freeSpace ?? FreeBytes;

    internal sealed record AppSources(Guid AppId, string? DataFolder, IReadOnlyList<string> Volumes);

    public async Task<HostBackupResult> RunAsync(HostBackupRequest request, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(request.RepositoryPassword)) throw new InvalidDataException("The repository password is empty.");
        if (request.Keep is < 1 or > 365) throw new InvalidDataException("Keep between 1 and 365 backups.");
        var started = Stopwatch.StartNew();
        var errors = new List<string>();
        var added = 0L;
        var apps = 0;
        var localRepository = Path.Combine(workspace.WorkspaceRoot, "backups", "restic");
        Directory.CreateDirectory(localRepository);
        var environment = Environment(request);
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
        var containers = await ListContainersAsync(app.AppId, token);
        var paused = new List<string>();
        InvalidOperationException? failure = null;
        long added = 0;
        try
        {
            foreach (var id in containers)
            {
                var pause = await run(["pause", id], local, token);
                if (pause.ExitCode != 0) throw new InvalidOperationException("Could not pause the app for its backup: " + Tail(pause.Error));
                paused.Add(id);
            }
            added = await BackUpLocalAsync(app, localRepository, local, token);
        }
        catch (InvalidOperationException exception) { failure = exception; }
        var notResumed = new List<string>();
        foreach (var id in paused)
        {
            var resume = await run(["unpause", id], local, CancellationToken.None);
            if (resume.ExitCode != 0) notResumed.Add(Tail(resume.Error));
        }
        if (notResumed.Count > 0)
            throw new InvalidOperationException("Could not resume the app after its backup: " + string.Join("; ", notResumed) + (failure is null ? "" : " (" + failure.Message + ")"));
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
        var copy = await run(ResticArguments(bucket, app, localRepository, from, ["copy", "--from-repo", FromRepository, "--tag", Tag(app)], withSources: false, local: false), from, token);
        if (copy.ExitCode != 0) throw new InvalidOperationException("Sending the backup to storage failed: " + Tail(copy.Error));
    }

    private IReadOnlyList<string> Paths(AppSources app)
        => [.. (app.DataFolder is null ? [] : new[] { SourceData }), .. app.Volumes.Select(name => SourceVolumes + "/" + name)];

    private IReadOnlyList<string> ResticArguments(string repository, AppSources app, string localRepository, IReadOnlyDictionary<string, string> environment,
        IReadOnlyList<string> command, bool withSources, bool local, bool writable = false, bool mountLocal = false)
    {
        var arguments = new List<string> { "run", "--rm", "--name", "automaton-backup-" + Guid.NewGuid().ToString("N") };
        if (local) arguments.AddRange(["--network", "none"]);
        foreach (var name in environment.Keys) arguments.AddRange(["-e", name]);
        var usesLocalRepository = local || mountLocal || command.Contains("--from-repo");
        if (usesLocalRepository) arguments.AddRange(["-v", $"{mapPath(localRepository)}:{FromRepository}"]);
        if (withSources)
        {
            if (app.DataFolder is not null) arguments.AddRange(["-v", $"{mapPath(app.DataFolder)}:{SourceData}{(writable ? "" : ":ro")}"]);
            foreach (var name in app.Volumes) arguments.AddRange(["-v", $"{name}:{SourceVolumes}/{name}{(writable ? "" : ":ro")}"]);
        }
        var target = local ? FromRepository : repository;
        arguments.AddRange(["--entrypoint", "restic", ResticImage, "-r", target, .. command]);
        return arguments;
    }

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

    private async Task<IReadOnlyList<string>> ListContainersAsync(Guid appId, CancellationToken token)
    {
        var listed = await run(["ps", "-q", "--filter", $"label={AppLabel}={appId:D}"], new Dictionary<string, string>(), token);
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
}
