using System.Diagnostics;
using Automaton.Core.Models;

namespace Automaton.Runner.Console.Services;

internal sealed partial class HostBackupService
{
    private const int SafetyKeep = 3;
    private const int LastResticError = 12;

    public Task<HostRestoreResult> RestoreAsync(HostRestoreRequest request, CancellationToken token) => AloneAsync(() => RestoreAppAsync(request, token), token);

    private async Task<HostRestoreResult> RestoreAppAsync(HostRestoreRequest request, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(request.RepositoryPassword) || string.IsNullOrWhiteSpace(request.SourcePassword))
            throw new InvalidDataException("The repository password is empty.");
        var started = Stopwatch.StartNew();
        var localRepository = Path.Combine(workspace.WorkspaceRoot, "backups", "restic");
        Directory.CreateDirectory(localRepository);
        await FindWorkspaceVolumeAsync(token);
        await ClearLocksAsync(localRepository, request.RepositoryPassword, token);
        var app = await FindAppAsync(request.AppId, token);
        var local = new Dictionary<string, string> { ["RESTIC_PASSWORD"] = request.RepositoryPassword };
        if (request.Storage is { } storage) await PullFromBucketAsync(app, request, storage, localRepository, token);
        var restored = await LatestSnapshotAsync(app, localRepository, local, token);
        try { return new(await RestoreWhileStoppedAsync(app.AppId, localRepository, local, token), restored, (int)started.Elapsed.TotalSeconds); }
        finally { HoldEnded?.Invoke(); }
    }

    private async Task<AppSources> FindAppAsync(Guid appId, CancellationToken token)
        => (await FindAppsAsync(token)).FirstOrDefault(item => item.AppId == appId)
            ?? throw new InvalidOperationException("This machine holds no data for that app. Deploy the app here first.");

    private AppSources WithDataFolder(AppSources app)
        => app.DataFolder is not null ? app : app with { DataFolder = Directory.CreateDirectory(Path.Combine(workspace.DataRoot, app.AppId.ToString())).FullName };

    private async Task PullFromBucketAsync(AppSources app, HostRestoreRequest request, BackupStorageAccess storage, string localRepository, CancellationToken token)
    {
        var bucket = $"s3:{storage.Endpoint.TrimEnd('/')}/{storage.Bucket}/runner-{request.SourceRunnerId:N}";
        var environment = new Dictionary<string, string>
        {
            ["RESTIC_PASSWORD"] = request.RepositoryPassword,
            ["RESTIC_FROM_PASSWORD"] = request.SourcePassword,
            ["AWS_ACCESS_KEY_ID"] = storage.AccessKey,
            ["AWS_SECRET_ACCESS_KEY"] = storage.SecretKey,
            ["AWS_DEFAULT_REGION"] = storage.Region
        };
        var check = await run(ResticArguments(FromRepository, app, localRepository, environment, ["cat", "config"], withSources: false, local: false, mountLocal: true), environment, token);
        if (check.ExitCode != 0)
        {
            var init = await run(ResticArguments(FromRepository, app, localRepository, environment, ["init", "--copy-chunker-params", "--from-repo", bucket], withSources: false, local: false), environment, token);
            if (init.ExitCode != 0) throw new InvalidOperationException("Could not create the local repository: " + Tail(init.Error));
        }
        var copy = await run(ResticArguments(FromRepository, app, localRepository, environment, ["copy", "--from-repo", bucket, "--tag", Tag(app), "latest"], withSources: false, local: false), environment, token);
        if (copy.ExitCode != 0) throw new InvalidOperationException("Fetching the backup from storage failed: " + Tail(copy.Error));
    }

    private async Task<string> LatestSnapshotAsync(AppSources app, string localRepository, IReadOnlyDictionary<string, string> environment, CancellationToken token)
    {
        var listed = await run(ResticArguments(localRepository, app, localRepository, environment, ["snapshots", "--json", "--latest", "1", "--tag", Tag(app)], withSources: false, local: true), environment, token);
        if (listed.ExitCode != 0) throw new InvalidOperationException("Could not read the backups of this app: " + Tail(listed.Error));
        using var document = System.Text.Json.JsonDocument.Parse(listed.Output.Length == 0 ? "[]" : listed.Output);
        var newest = document.RootElement.EnumerateArray().Select(item => item.TryGetProperty("short_id", out var id) ? id.GetString() : null).LastOrDefault(id => id is not null);
        return newest ?? throw new InvalidOperationException("There is no backup of this app on this machine.");
    }

    private async Task<string> RestoreWhileStoppedAsync(Guid appId, string localRepository, IReadOnlyDictionary<string, string> environment, CancellationToken token)
    {
        using var restoring = DataGate.BeginRestore(appId);
        // Read again: the app can have been deleted while its backup was fetched.
        var app = WithDataFolder(await FindAppAsync(appId, token));
        await SettleAsync(app.AppId, token);
        var running = await ListContainersAsync(app.AppId, token);
        // An app that runs again after a cut-off restore was started by its owner: its data counts as good.
        var before = running.Count == 0 ? Recall(app.AppId) : null;
        var stopped = before is null ? [] : (await ListContainersAsync(app.AppId, token, all: true)).Intersect(before.Containers).ToList();
        var work = new OpenWork(app.AppId, Stopped: true, [.. running, .. stopped], Safety: before?.Safety, CutOff: before is not null);
        work = await HoldUsersAsync(work, app, restoring, token);
        Remember(work);
        Exception? failure = null;
        try
        {
            await StopForRestoreAsync(work.UserContainers!, [], environment, token);
            await StopForRestoreAsync(running, stopped, environment, token);
            // A second safety backup would hold the incomplete data, and could push out the good one.
            if (before?.Safety is null) work = work with { Safety = await SafetyBackupAsync(app, localRepository, environment, token, removeOld: before is null) };
            var (ended, error) = await ReplaceDataAsync(app, work, localRepository, environment);
            work = work with { CutOff = ended == RestoreEnd.CutOff || work.CutOff && ended == RestoreEnd.Failed };
            if (ended == RestoreEnd.CutOff) throw new InvalidOperationException(CutOffMessage(work));
            if (ended == RestoreEnd.Failed) throw new InvalidOperationException("The restore failed; the safety backup of the current data is kept: " + error);
        }
        catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException) { failure = exception; }
        if (!work.CutOff) await StartAfterRestoreAsync(work, stopped, environment, failure);
        else if (Recall(app.AppId) is { Writer: null } cutOff) await ReleaseUsersAsync(cutOff, CancellationToken.None);
        return failure is null ? work.Safety ?? "" : throw failure;
    }

    private async Task StopForRestoreAsync(IReadOnlyList<string> running, List<string> stopped, IReadOnlyDictionary<string, string> environment, CancellationToken token)
    {
        foreach (var id in running)
        {
            var stop = await run(["stop", id], environment, CancellationToken.None);
            if (stop.ExitCode != 0) throw new InvalidOperationException("Could not stop the app for its restore: " + Tail(stop.Error));
            stopped.Add(id);
            token.ThrowIfCancellationRequested();
        }
    }

    private async Task<string> SafetyBackupAsync(AppSources app, string localRepository, IReadOnlyDictionary<string, string> environment, CancellationToken token, bool removeOld)
    {
        var safety = (await SnapshotLocalAsync(app, localRepository, environment, "safety-" + Tag(app), token)).Snapshot;
        if (removeOld) await ForgetAsync(app, localRepository, localRepository, SafetyKeep, environment, token, "safety-" + Tag(app));
        return safety;
    }

    /// <summary>
    /// Once it overwrites the app's data it must finish: a cancel here would start the app on half-restored data. Its container
    /// is kept until the result is known, so a new Runner can still read how it ended.
    /// </summary>
    private async Task<(RestoreEnd Ended, string Error)> ReplaceDataAsync(AppSources app, OpenWork work, string localRepository, IReadOnlyDictionary<string, string> environment)
    {
        var includes = Paths(app).SelectMany(path => new[] { "--include", path });
        var replace = ResticArguments(localRepository, app, localRepository, environment,
            ["restore", "latest", "--tag", Tag(app), "--target", "/", "--delete", .. includes], withSources: true, local: true, writable: true)
            .Where(argument => argument != "--rm").ToList();
        var writer = replace[replace.IndexOf("--name") + 1];
        Remember(work with { Writer = writer });
        var restore = await run(replace, environment, CancellationToken.None);
        var ended = restore.ExitCode == 0 ? RestoreEnd.Done : await HowItFailedAsync(writer, restore.ExitCode);
        // Without an answer from Docker the note keeps the container's name: the result is read once Docker is back.
        if (ended is null) return (RestoreEnd.CutOff, "");
        Remember(work with { CutOff = ended == RestoreEnd.CutOff || work.CutOff && ended == RestoreEnd.Failed });
        await run(["rm", writer], environment, CancellationToken.None);
        return (ended.Value, Tail(restore.Error));
    }

    private const int DockerCouldNotRun = 125;

    private enum RestoreEnd { Done, Failed, CutOff }

    /// <summary>restic's own error codes are small. Anything else means it was stopped from outside, such as a machine that shuts down.</summary>
    private async Task<RestoreEnd?> HowItFailedAsync(string writer, int exitCode)
    {
        var state = await run(["container", "inspect", "--format", "{{.State.Status}} {{.State.ExitCode}}", writer], new Dictionary<string, string>(), CancellationToken.None);
        if (state.ExitCode != 0) return !IsMissing(state.Error) ? null : exitCode == DockerCouldNotRun ? RestoreEnd.Failed : RestoreEnd.CutOff;
        var parts = state.Output.Trim().Split(' ');
        if (parts[0] == "created") return RestoreEnd.Failed;
        if (parts[0] is "running" or "paused") return null;
        if (parts.Length == 2 && int.TryParse(parts[1], out var code)) exitCode = code;
        return exitCode is > 0 and <= LastResticError ? RestoreEnd.Failed : exitCode == 0 ? RestoreEnd.Done : RestoreEnd.CutOff;
    }

    private async Task StartAfterRestoreAsync(OpenWork work, IReadOnlyList<string> stopped, IReadOnlyDictionary<string, string> environment, Exception? failure)
    {
        var notResumed = new List<string>();
        foreach (var id in stopped)
        {
            var started = await run(["start", id], environment, CancellationToken.None);
            if (started.ExitCode != 0 && !IsMissing(started.Error)) notResumed.Add(Tail(started.Error));
        }
        var (failed, error) = await StartUsersAsync(work, CancellationToken.None);
        var because = failure is null ? "" : " (" + failure.Message + ")";
        if (notResumed.Count > 0)
            throw new InvalidOperationException("Could not start the app again after its restore: " + string.Join("; ", notResumed) + because);
        if (failed.Count > 0)
        {
            Remember(work with { Containers = [], UserContainers = failed });
            throw new InvalidOperationException("Could not start an app that uses this app's data again after the restore: " + error + because);
        }
        Forget(work.AppId);
    }
}
