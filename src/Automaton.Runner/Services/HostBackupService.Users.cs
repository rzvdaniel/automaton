using Microsoft.Extensions.Logging;

namespace Automaton.Runner.Console.Services;

internal sealed partial class HostBackupService
{
    private sealed record VolumeUser(string Container, Guid App, bool Runs);

    private async Task<OpenWork> HoldUsersAsync(OpenWork work, AppSources app, AppDataGate.Restore restoring, CancellationToken token)
    {
        restoring.Hold([.. (await ListUsersAsync(app, token)).Select(user => user.App).Distinct()]);
        // Read again: until they were held, one of them could still start.
        var running = restoring.Users.Count == 0 ? [] : (await ListUsersAsync(app, token)).Where(user => user.Runs).Select(user => user.Container);
        return work with { Users = restoring.Users, UserContainers = [.. running.Union(Recall(app.AppId)?.UserContainers ?? [])] };
    }

    private async Task<IReadOnlyList<VolumeUser>> ListUsersAsync(AppSources app, CancellationToken token)
    {
        var users = new List<VolumeUser>();
        foreach (var volume in app.Volumes)
        {
            var listed = await run(["ps", "-a", "--filter", "volume=" + volume, "--filter", "label=" + AppLabel,
                "--format", "{{.ID}}|{{.Label \"" + AppLabel + "\"}}|{{.State}}"], new Dictionary<string, string>(), token);
            if (listed.ExitCode != 0) throw new InvalidOperationException("Could not list the apps that use this app's data: " + Tail(listed.Error));
            users.AddRange(listed.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(line => line.Split('|'))
                .Where(parts => parts.Length == 3 && Guid.TryParse(parts[1], out var id) && id != app.AppId)
                .Select(parts => new VolumeUser(parts[0], Guid.Parse(parts[1]), parts[2] is "running" or "restarting" or "paused")));
        }
        return users;
    }

    private async Task<string?> StartUsersAsync(OpenWork work, CancellationToken token)
    {
        string? error = null;
        foreach (var id in work.UserContainers ?? [])
        {
            var started = await run(["start", id], new Dictionary<string, string>(), token);
            if (started.ExitCode == 0 || IsMissing(started.Error)) continue;
            error ??= Tail(started.Error);
            logger?.LogWarning("Container {Container}, which uses data of app {AppId}, was not started again: {Reason}", id, work.AppId, Tail(started.Error));
        }
        return error;
    }

    private static bool HasUsers(OpenWork work) => work.UserContainers is { Count: > 0 };

    /// <summary>After a cut-off restore only the restored app stays stopped: nothing writes its data any more.</summary>
    private async Task ReleaseUsersAsync(OpenWork work, CancellationToken token)
    {
        if (!HasUsers(work) || await StartUsersAsync(work, token) is not null) return;
        Remember(work with { Users = null, UserContainers = null });
        HoldEnded?.Invoke();
    }
}
