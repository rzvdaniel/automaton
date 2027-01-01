using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Automaton.Runner.Console.Services;

internal sealed partial class HostBackupService
{
    /// <summary>
    /// Kept on disk while an app is paused or stopped for its data, so the next start of the Runner can finish what this one could not.
    /// <c>Writer</c> is the container that replaces the app's data; <c>CutOff</c> means such a restore ended halfway.
    /// <c>Users</c> are other apps with access to this data, <c>UserContainers</c> those of their containers that must run again.
    /// </summary>
    internal sealed record OpenWork(Guid AppId, bool Stopped, IReadOnlyList<string> Containers, string? Writer = null, string? Safety = null, bool CutOff = false,
        IReadOnlyList<Guid>? Users = null, IReadOnlyList<string>? UserContainers = null);

    private const string NamePrefix = "automaton-backup-";
    private string? instance;

    /// <summary>Part of every container name here, and kept on disk: the next Runner finds the containers this one left behind.</summary>
    private string Instance
    {
        get
        {
            if (instance is not null) return instance;
            var file = Path.Combine(workspace.WorkspaceRoot, "backups", "instance");
            if (File.Exists(file) && Guid.TryParse(File.ReadAllText(file), out var known)) return instance = known.ToString("N");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, instance = Guid.NewGuid().ToString("N"));
            return instance;
        }
    }

    private string WorkFolder => Path.Combine(workspace.WorkspaceRoot, "backups", "open");

    private string WorkFile(Guid appId) => Path.Combine(WorkFolder, appId.ToString("N") + ".json");

    private void Remember(OpenWork work)
    {
        Directory.CreateDirectory(WorkFolder);
        var temporary = WorkFile(work.AppId) + ".tmp";
        using (var stream = File.Create(temporary))
        {
            JsonSerializer.Serialize(stream, work);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, WorkFile(work.AppId), overwrite: true);
    }

    /// <summary>Tells the runtime manager to look at once at an app it was not allowed to start.</summary>
    internal event Action? HoldEnded;

    private void Forget(Guid appId)
    {
        File.Delete(WorkFile(appId));
        HoldEnded?.Invoke();
    }

    private OpenWork? Recall(Guid appId)
    {
        try { return JsonSerializer.Deserialize<OpenWork>(File.ReadAllText(WorkFile(appId))); }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (JsonException exception)
        {
            // What it said is lost, so the data counts as incomplete.
            logger?.LogWarning(exception, "The backup note of app {AppId} cannot be read.", appId);
            return new(appId, Stopped: true, [], CutOff: true);
        }
    }

    private AppDataGate? dataGate;

    internal AppDataGate DataGate => LazyInitializer.EnsureInitialized(ref dataGate, () => new(id => OpenNotes()
        .Where(work => work.Writer is not null && (work.AppId == id || work.Users?.Contains(id) == true)).OrderByDescending(work => work.AppId == id).FirstOrDefault()?.AppId));

    /// <summary>Why the Runner must not start this app now, or null.</summary>
    internal string? StartHold(Guid appId)
        => DataGate.WhyNot(appId) ?? (Recall(appId) is { CutOff: true } work ? CutOffMessage(work) : null);

    private static string CutOffMessage(OpenWork work)
        => $"The restore of this app was cut off, so its data may be incomplete. Restore it again." + (work.Safety is null ? "" : $" The data from before is in the safety backup {work.Safety}.");

    /// <summary>Its owner started the app after a cut-off restore, so its data counts as good.</summary>
    internal void AppServes(Guid appId)
    {
        if (Recall(appId) is not { CutOff: true, Writer: null } work) return;
        if (HasUsers(work)) Remember(work with { CutOff = false, Containers = [] });
        else Forget(appId);
    }

    internal void AppDeleted(Guid appId) => AppServes(appId);

    private List<OpenWork> OpenNotes()
        => !Directory.Exists(WorkFolder) ? [] : [.. Directory.GetFiles(WorkFolder, "*.json")
            .Select(file => Guid.TryParse(Path.GetFileNameWithoutExtension(file), out var id) ? Recall(id) : null).OfType<OpenWork>()];

    /// <summary>Tries again what recovery could not finish. Does nothing while a backup or restore runs: its notes are in use.</summary>
    internal async Task RetryOpenAsync(CancellationToken token)
    {
        if (!OpenNotes().Any(IsOpen) || !await alone.WaitAsync(0, token)) return;
        try
        {
            foreach (var work in OpenNotes().Where(IsOpen))
            {
                try { await SettleAsync(work.AppId, token); }
                catch (InvalidOperationException exception) { logger?.LogWarning("App {AppId}: {Reason}", work.AppId, exception.Message); }
            }
        }
        finally { alone.Release(); }
    }

    private static bool IsOpen(OpenWork work) => work.Writer is not null || !work.CutOff || HasUsers(work);

    /// <summary>
    /// Runs before the Runner starts its apps. The returned task ends when the restores that outlived the last Runner have ended;
    /// until then no other backup or restore starts.
    /// </summary>
    internal async Task<Task> RecoverAsync(CancellationToken token, CancellationToken stopping)
    {
        if (!Directory.Exists(Path.Combine(workspace.WorkspaceRoot, "backups"))) return Task.CompletedTask;
        await alone.WaitAsync(token);
        var writing = new List<OpenWork>();
        try
        {
            await EndLeftoversAsync(token);
            Directory.CreateDirectory(WorkFolder);
            foreach (var work in OpenNotes())
            {
                if (work.Writer is not null) writing.Add(work);
                else if (work.CutOff) await KeepStoppedAsync(work, token);
                else await ResumeAsync(work, token);
            }
        }
        catch
        {
            alone.Release();
            throw;
        }
        return FinishRestoresAsync(writing, stopping);
    }

    /// <summary>Finishes what an earlier try could not, for example because Docker did not answer. Only a cut-off restore stays open.</summary>
    private async Task SettleAsync(Guid appId, CancellationToken token)
    {
        if (Recall(appId) is not { } work) return;
        if (work.Writer is not null) await FinishRestoreAsync(work, token);
        else if (!work.CutOff) await ResumeAsync(work, token);
        else await ReleaseUsersAsync(work, token);
        if (Recall(appId) is { CutOff: false } or { Writer: not null })
            throw new InvalidOperationException(Recall(appId) is { Containers.Count: 0, Writer: null } left && HasUsers(left)
                ? "An app that uses this app's data could not be started again after an earlier restore. Deploy or delete that app, then try again."
                : "An earlier backup or restore of this app was interrupted, and the app could not be resumed yet.");
    }

    private async Task ResumeAsync(OpenWork work, CancellationToken token)
    {
        if (await EndLeftoversAsync(token)) await StartAgainAsync(work, token);
        else logger?.LogWarning("App {AppId} may still be paused after an interrupted backup.", work.AppId);
    }

    /// <summary>
    /// Ends the containers an earlier Runner left running, except one that replaces an app's data. Only for a caller that holds
    /// <c>alone</c>, so none of them is in use. False when one could not be ended.
    /// </summary>
    private async Task<bool> EndLeftoversAsync(CancellationToken token)
    {
        var none = new Dictionary<string, string>();
        var left = await run(["ps", "--format", "{{.Names}}", "--filter", $"name=^{NamePrefix}{Instance}-"], none, token);
        if (left.ExitCode != 0) return false;
        var writers = OpenNotes().Select(work => work.Writer).ToHashSet();
        var ended = true;
        foreach (var name in left.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(name => !writers.Contains(name)))
            ended &= (await run(["stop", name], none, token)).ExitCode == 0;
        return ended;
    }

    /// <summary>
    /// A machine that stops leaves restic's lock in the local repository, which blocks every later clean-up and restore.
    /// Only this Runner uses that repository, so once nothing of an earlier one runs, every lock in it is old.
    /// restic runs as root and keeps the folder to itself, so only restic can tell whether a lock is there.
    /// </summary>
    private async Task ClearLocksAsync(string localRepository, string password, CancellationToken token)
    {
        if (!Directory.Exists(Path.Combine(localRepository, "locks")) || OpenNotes().Any(work => work.Writer is not null) || !await EndLeftoversAsync(token)) return;
        var environment = new Dictionary<string, string> { ["RESTIC_PASSWORD"] = password };
        var unlock = await run(ResticArguments(localRepository, new(Guid.Empty, null, []), localRepository, environment,
            ["unlock", "--remove-all"], withSources: false, local: true), environment, token);
        if (unlock.ExitCode == 0 && unlock.Output.Contains("removed", StringComparison.Ordinal)) logger?.LogInformation("Removed the locks that an interrupted backup left in the local repository.");
        else if (unlock.ExitCode != 0) logger?.LogWarning("The locks of an interrupted backup could not be removed: {Reason}", Tail(unlock.Error));
    }

    /// <summary>After a restart of the machine Docker has already started some of them, or a deploy replaced them: those need nothing.</summary>
    private async Task StartAgainAsync(OpenWork work, CancellationToken token)
    {
        var (failed, _) = await StartUsersAsync(work, token);
        foreach (var id in work.Containers)
        {
            var started = await run([work.Stopped ? "start" : "unpause", id], new Dictionary<string, string>(), token);
            if (started.ExitCode == 0 || NothingToResume(started.Error)) continue;
            logger?.LogWarning("Container {Container} of app {AppId} was not resumed: {Reason}", id, work.AppId, Tail(started.Error));
            return;
        }
        if (failed.Count > 0)
        {
            Remember(work with { Containers = [], UserContainers = failed });
            return;
        }
        Forget(work.AppId);
        logger?.LogInformation("App {AppId} was resumed after its backup or restore was interrupted.", work.AppId);
    }

    private static bool NothingToResume(string error)
        => error.Contains("is not paused", StringComparison.OrdinalIgnoreCase) || IsMissing(error);

    private static bool IsMissing(string error) => error.Contains("No such container", StringComparison.OrdinalIgnoreCase);

    private async Task FinishRestoresAsync(List<OpenWork> restores, CancellationToken token)
    {
        try
        {
            foreach (var work in restores) await FinishRestoreAsync(work, token);
        }
        catch (OperationCanceledException) { }
        finally { alone.Release(); }
    }

    private async Task FinishRestoreAsync(OpenWork work, CancellationToken token)
    {
        var none = new Dictionary<string, string>();
        var status = await run(["container", "inspect", "--format", "{{.State.Status}}", work.Writer!], none, token);
        var neverStarted = status.ExitCode == 0 && status.Output.Trim() == "created";
        // Someone removed it before its result was read, so the data counts as incomplete.
        var missing = status.ExitCode != 0 && IsMissing(status.Error);
        var ended = status.ExitCode == 0 && !neverStarted ? await run(["wait", work.Writer!], none, token) : status;
        if (ended.ExitCode != 0 && !missing)
        {
            logger?.LogWarning("The restore of app {AppId} could not be followed: {Reason}", work.AppId, Tail(ended.Error));
            return;
        }
        var cutOff = neverStarted ? work.CutOff : missing || ended.Output.Trim() != "0";
        var writer = work.Writer!;
        work = work with { Writer = null, CutOff = cutOff };
        Remember(work);
        if (status.ExitCode == 0) await run(["rm", writer], none, token);
        if (cutOff) await KeepStoppedAsync(work, token);
        else await StartAgainAsync(work, token);
    }

    private Task KeepStoppedAsync(OpenWork work, CancellationToken token)
    {
        logger?.LogWarning("App {AppId} stays stopped. {Reason}", work.AppId, CutOffMessage(work));
        return ReleaseUsersAsync(work, token);
    }
}
