using System.Diagnostics;
using System.Text.Json;
using Automaton.Core.Models;

namespace Automaton.Runner.Console.Services;

internal sealed partial class HostBackupService
{
    private const string AppTagPrefix = "app-";

    public Task<HostDrillResult> DrillAsync(HostDrillRequest request, CancellationToken token) => AloneAsync(() => TestRestoreAsync(request, token), token);

    private async Task<HostDrillResult> TestRestoreAsync(HostDrillRequest request, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(request.RepositoryPassword)) throw new InvalidDataException("The repository password is empty.");
        var started = Stopwatch.StartNew();
        var localRepository = Path.Combine(workspace.WorkspaceRoot, "backups", "restic");
        if (!Directory.Exists(localRepository)) throw new InvalidOperationException("This machine has no backups to test yet.");
        await FindWorkspaceVolumeAsync(token);
        await ClearLocksAsync(localRepository, request.RepositoryPassword, token);
        var environment = new Dictionary<string, string> { ["RESTIC_PASSWORD"] = request.RepositoryPassword };
        var none = new AppSources(Guid.Empty, null, []);
        var check = await run(ResticArguments(localRepository, none, localRepository, environment, ["check"], withSources: false, local: true), environment, token);
        if (check.ExitCode != 0) throw new InvalidOperationException("The backup repository check failed: " + Tail(check.Error + check.Output));
        var apps = await SnapshotAppsAsync(none, localRepository, environment, token);
        if (apps.Count == 0) throw new InvalidOperationException("The repository holds no app backups to test.");
        foreach (var app in apps)
        {
            var files = await RestoreAppIntoScratchAsync(app, localRepository, environment, token);
            if (files > 0) return new(apps.Count, app, files, (int)started.Elapsed.TotalSeconds);
        }
        throw new InvalidOperationException($"The test restore of {apps.Count} app(s) produced no files.");
    }

    private async Task<int> RestoreAppIntoScratchAsync(Guid app, string localRepository, IReadOnlyDictionary<string, string> environment, CancellationToken token)
    {
        var none = new AppSources(Guid.Empty, null, []);
        var scratch = Path.Combine(workspace.WorkspaceRoot, "backups", "drill-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            var restore = await run(ResticArguments(localRepository, none, localRepository, environment,
                ["restore", "latest", "--tag", AppTagPrefix + app.ToString("D"), "--target", DrillTarget], withSources: false, local: true, scratch: scratch), environment, token);
            if (restore.ExitCode != 0) throw new InvalidOperationException($"The test restore of app {app:D} failed: " + Tail(restore.Error));
            return Directory.EnumerateFiles(scratch, "*", SearchOption.AllDirectories).Count();
        }
        finally
        {
            try { Directory.Delete(scratch, recursive: true); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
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
