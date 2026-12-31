namespace Automaton.Runner.Console.Services;

internal sealed class AppDataGate(Func<Guid, Guid?>? writing = null)
{
    internal const string RestoringText = "A restore is still replacing the data of this app. It starts when the restore ends.";
    internal const string StartingText = "This app is being deployed or started right now. Restore it when that has finished.";
    internal const string UserStartingText = "An app that uses this app's data is being deployed or started right now. Restore this app when that has finished.";

    internal const string DeletingText = "This app is being deleted, so its data cannot be restored.";
    internal const string NotDeletedText = "A restore is still replacing the data of this app. Try again when the restore has ended.";

    private readonly object gate = new();
    private readonly List<Restore> restores = [];
    private readonly List<Start> starts = [];
    private readonly List<Deletion> deletions = [];

    internal static string UserText(Guid restored)
        => $"A restore is still replacing data of app {restored:D}, which this app uses. This app can start when the restore ends.";

    internal IDisposable BeginStart(Guid appId)
        => TryBeginStart(appId, [], out var reason) ?? throw new InvalidOperationException(reason);

    internal IDisposable? TryBeginStart(Guid appId, IEnumerable<Guid> sources, out string? reason)
    {
        var start = new Start(this, appId, [.. sources]);
        lock (gate)
        {
            reason = WhyNot(appId) ?? start.Sources.Where(source => RestoredFor(source) == source).Select(UserText).FirstOrDefault();
            if (reason is not null) return null;
            starts.Add(start);
        }
        return start;
    }

    internal Restore BeginRestore(Guid appId)
    {
        var restore = new Restore(this, appId);
        lock (gate)
        {
            if (deletions.Any(deletion => deletion.App == appId)) throw new InvalidOperationException(DeletingText);
            if (starts.Any(start => start.App == appId)) throw new InvalidOperationException(StartingText);
            if (starts.Any(start => start.Sources.Contains(appId))) throw new InvalidOperationException(UserStartingText);
            restores.Add(restore);
        }
        return restore;
    }

    internal IDisposable BeginDeletion(Guid appId)
    {
        var deletion = new Deletion(this, appId);
        lock (gate)
        {
            if (restores.Any(restore => restore.App == appId) || writing?.Invoke(appId) == appId) throw new InvalidOperationException(NotDeletedText);
            deletions.Add(deletion);
        }
        return deletion;
    }

    internal string? WhyNot(Guid appId)
        => RestoredFor(appId) is not { } restored ? null : restored == appId ? RestoringText : UserText(restored);

    private Guid? RestoredFor(Guid appId)
    {
        lock (gate)
            return (restores.Find(restore => restore.App == appId) ?? restores.Find(restore => restore.Users.Contains(appId)))?.App ?? writing?.Invoke(appId);
    }

    private sealed record Start(AppDataGate Owner, Guid App, IReadOnlyList<Guid> Sources) : IDisposable
    {
        public void Dispose() { lock (Owner.gate) Owner.starts.RemoveAll(start => ReferenceEquals(start, this)); }
    }

    private sealed class Deletion(AppDataGate owner, Guid app) : IDisposable
    {
        internal Guid App => app;

        public void Dispose() { lock (owner.gate) owner.deletions.Remove(this); }
    }

    internal sealed class Restore(AppDataGate owner, Guid app) : IDisposable
    {
        internal Guid App => app;
        internal IReadOnlyList<Guid> Users { get; private set; } = [];

        internal void Hold(IReadOnlyList<Guid> users)
        {
            lock (owner.gate)
            {
                if (owner.starts.Any(start => users.Contains(start.App))) throw new InvalidOperationException(UserStartingText);
                Users = users;
            }
        }

        public void Dispose() { lock (owner.gate) owner.restores.Remove(this); }
    }
}
