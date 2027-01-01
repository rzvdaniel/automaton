using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Automaton.Core.Models;
using Microsoft.Extensions.Logging;

namespace Automaton.Runner.Console.Services;

internal sealed partial class HostBackupService
{
    private const string AppTagPrefix = "app-";
    private const string DrillPrefix = "drill-";

    public Task<HostDrillResult> DrillAsync(HostDrillRequest request, CancellationToken token) => AloneAsync(() => TestRestoreAsync(request, token), token);

    private async Task<HostDrillResult> TestRestoreAsync(HostDrillRequest request, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(request.RepositoryPassword)) throw new InvalidDataException("The repository password is empty.");
        var started = Stopwatch.StartNew();
        var localRepository = Path.Combine(workspace.WorkspaceRoot, "backups", "restic");
        if (!Directory.Exists(localRepository)) throw new InvalidOperationException("This machine has no backups to test yet.");
        await FindWorkspaceVolumeAsync(token);
        await ClearLocksAsync(localRepository, request.RepositoryPassword, token);
        await RemoveOldDrillsAsync(token);
        var environment = new Dictionary<string, string> { ["RESTIC_PASSWORD"] = request.RepositoryPassword };
        var none = new AppSources(Guid.Empty, null, []);
        var check = await run(ResticArguments(localRepository, none, localRepository, environment, ["check"], withSources: false, local: true), environment, token);
        if (check.ExitCode != 0) throw new InvalidOperationException("The backup repository check failed: " + Tail(check.Error + check.Output));
        var apps = await SnapshotAppsAsync(none, localRepository, environment, token);
        if (apps.Count == 0) throw new InvalidOperationException("The repository holds no app backups to test.");
        foreach (var app in apps)
        {
            var files = await RestoreInContainerAsync(app, localRepository, environment, token);
            if (files > 0) return new(apps.Count, app, files, (int)started.Elapsed.TotalSeconds);
        }
        throw new InvalidOperationException($"The test restore of {apps.Count} app(s) produced no files.");
    }

    /// <summary>Restores inside the container, so the copy is gone with it. The files keep their owners, so only root there can count them all.</summary>
    private async Task<int> RestoreInContainerAsync(Guid app, string localRepository, IReadOnlyDictionary<string, string> environment, CancellationToken token)
    {
        var arguments = ResticArguments(localRepository, new(Guid.Empty, null, []), localRepository, environment,
            ["restore", "latest", "--tag", AppTagPrefix + app.ToString("D"), "--target", DrillTarget], withSources: false, local: true).ToList();
        arguments[arguments.IndexOf("--entrypoint") + 1] = "sh";
        arguments.InsertRange(arguments.IndexOf(ResticImage) + 1, ["-c", $"restic \"$@\" >&2 && find {DrillTarget} ! -type d | wc -l", "sh"]);
        var restore = await run(arguments, environment, token);
        if (restore.ExitCode != 0) throw new InvalidOperationException($"The test restore of app {app:D} failed: " + Tail(restore.Error));
        return int.Parse(restore.Output.Trim(), CultureInfo.InvariantCulture);
    }

    /// <summary>Earlier Runners restored into a folder here and could not delete what root wrote. Only for a caller that holds <c>alone</c>.</summary>
    private async Task RemoveOldDrillsAsync(CancellationToken token)
    {
        foreach (var folder in Directory.GetDirectories(Path.Combine(workspace.WorkspaceRoot, "backups"), DrillPrefix + "*"))
        {
            if (!Guid.TryParseExact(Path.GetFileName(folder)[DrillPrefix.Length..], "N", out _)) continue;
            var none = new Dictionary<string, string>();
            var emptied = await run(["run", "--rm", "--name", $"{NamePrefix}{Instance}-{Guid.NewGuid():N}", "--network", "none", .. PathMount(folder, DrillTarget, readOnly: false),
                "--entrypoint", "find", ResticImage, DrillTarget, "-mindepth", "1", "-delete"], none, token);
            var reason = emptied.ExitCode == 0 ? null : Tail(emptied.Error);
            try { if (reason is null) Directory.Delete(folder); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { reason = exception.Message; }
            if (reason is null) logger?.LogInformation("Removed {Folder}, a copy of app data that an earlier backup test left.", folder);
            else logger?.LogWarning("{Folder}, a copy of app data that an earlier backup test left, could not be removed: {Reason}", folder, reason);
        }
    }

    private async Task<List<Guid>> SnapshotAppsAsync(AppSources none, string localRepository, IReadOnlyDictionary<string, string> environment, CancellationToken token)
    {
        var listed = await run(ResticArguments(localRepository, none, localRepository, environment, ["snapshots", "--json"], withSources: false, local: true), environment, token);
        if (listed.ExitCode != 0) throw new InvalidOperationException("Could not read the backups of this machine: " + Tail(listed.Error));
        using var document = JsonDocument.Parse(listed.Output.Length == 0 ? "[]" : listed.Output);
        var newestFirst = document.RootElement.EnumerateArray()
            .Select(item => (Time: item.TryGetProperty("time", out var time) ? time.GetString() ?? "" : "", Tags: item.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array ? tags.EnumerateArray().Select(tag => tag.GetString() ?? "").ToList() : []))
            .OrderByDescending(item => item.Time, StringComparer.Ordinal);
        return newestFirst.SelectMany(item => item.Tags).Where(tag => tag.StartsWith(AppTagPrefix, StringComparison.Ordinal) && Guid.TryParse(tag[AppTagPrefix.Length..], out _))
            .Select(tag => Guid.Parse(tag[AppTagPrefix.Length..])).Distinct().ToList();
    }
}
