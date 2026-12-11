using System.Diagnostics;
using System.Text.Json;
using Automaton.Core.Models;

namespace Automaton.Runner.Console.Services;

/// <summary>
/// Backs up this machine's apps (<c>host-backup</c>): each app's data folder and Compose volumes, found by their app labels, go into a
/// local restic repository and, when storage is sent, into one in the bucket. restic runs as a short-lived pinned container; storage
/// access and the repository password reach it through its environment only, never an argument or a file.
/// </summary>
internal sealed class HostBackupService(RunnerWorkspaceService workspace, HostBackupService.DockerRunner? docker = null, Func<string, long>? freeSpace = null)
{
    internal delegate Task<(int ExitCode, string Output, string Error)> DockerRunner(
        IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, CancellationToken token);

    internal const string ResticImage = "docker.io/restic/restic:0.18.1";
    internal const long SpareBytes = 1L << 30;
    private const string AppLabel = "com.automaton.app-id";
    private const string VolumeLabel = "com.automaton.resource=compose-app-volume";

    private readonly DockerRunner run = docker ?? RunDockerAsync;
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
        var paused = await ListContainersAsync(app.AppId, token);
        foreach (var id in paused) await run(["pause", id], environment, token);
        long added;
        try
        {
            added = await BackUpToAsync(app, localRepository, environment, token);
        }
        finally
        {
            foreach (var id in paused) await run(["unpause", id], environment, CancellationToken.None);
        }
        await ForgetAsync(app, localRepository, request.Keep, environment, token);
        if (request.Storage is { } storage)
        {
            var bucket = $"s3:{storage.Endpoint.TrimEnd('/')}/{storage.Bucket}/runner-{request.RunnerId:N}";
            added += await BackUpToAsync(app, bucket, environment, token);
            await ForgetAsync(app, bucket, request.Keep, environment, token);
        }
        return added;
    }

    private async Task ForgetAsync(AppSources app, string repository, int keep, IReadOnlyDictionary<string, string> environment, CancellationToken token)
        => await run(ResticArguments(repository, app, ["forget", "--tag", Tag(app), "--group-by", "tags", "--keep-last", keep.ToString(), "--prune"]), environment, token);

    private async Task<long> BackUpToAsync(AppSources app, string repository, IReadOnlyDictionary<string, string> environment, CancellationToken token)
    {
        var check = await run(ResticArguments(repository, app, ["cat", "config"]), environment, token);
        if (check.ExitCode != 0)
        {
            var init = await run(ResticArguments(repository, app, ["init"]), environment, token);
            if (init.ExitCode != 0) throw new InvalidOperationException("Could not open or create the backup repository: " + Tail(init.Error));
        }
        var paths = Paths(app);
        var backup = await run(ResticArguments(repository, app, ["backup", "--json", "--tag", Tag(app), .. paths]), environment, token);
        if (backup.ExitCode != 0) throw new InvalidOperationException("The backup failed: " + Tail(backup.Error));
        return DataAdded(backup.Output);
    }

    private IReadOnlyList<string> Paths(AppSources app)
        => [.. (app.DataFolder is null ? [] : new[] { app.DataFolder }), .. app.Volumes.Select(name => "/volumes/" + name)];

    private IReadOnlyList<string> ResticArguments(string repository, AppSources app, IReadOnlyList<string> command)
    {
        var arguments = new List<string> { "run", "--rm", "--name", "automaton-backup-" + Guid.NewGuid().ToString("N"), "--volumes-from", System.Environment.MachineName };
        arguments.AddRange(["-e", "RESTIC_PASSWORD", "-e", "AWS_ACCESS_KEY_ID", "-e", "AWS_SECRET_ACCESS_KEY", "-e", "AWS_DEFAULT_REGION"]);
        foreach (var name in app.Volumes) arguments.AddRange(["-v", $"{name}:/volumes/{name}:ro"]);
        arguments.AddRange(["--entrypoint", "restic", ResticImage, "-r", repository, .. command]);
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
        return listed.ExitCode != 0 ? [] : listed.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static bool IsSafeName(string name) => name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    internal static long DataAdded(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Reverse())
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.TryGetProperty("message_type", out var type) && type.GetString() == "summary"
                    && document.RootElement.TryGetProperty("data_added", out var bytes)) return bytes.GetInt64();
            }
            catch (JsonException) { }
        }
        return 0;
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
