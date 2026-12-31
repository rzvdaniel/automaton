namespace Automaton.Runner.Console.Services;

/// <summary>
/// Keeps an app from starting while a restore replaces its data, and a restore from beginning while the app starts.
/// <paramref name="writing"/> tells whether a restore that an earlier Runner began still writes the data of an app.
/// </summary>
internal sealed class AppDataGate(Func<Guid, bool>? writing = null)
{
    internal const string RestoringText = "A restore is still replacing the data of this app. It starts when the restore ends.";
    internal const string StartingText = "This app is being deployed or started right now. Restore it when that has finished.";

    private readonly object gate = new();
    private readonly HashSet<Guid> restoring = [];
    private readonly Dictionary<Guid, int> starting = [];

    /// <summary>Held while something starts the app. Throws while a restore replaces its data.</summary>
    internal IDisposable BeginStart(Guid appId)
        => TryBeginStart(appId) ?? throw new InvalidOperationException(RestoringText);

    /// <summary>Null while a restore replaces the app's data.</summary>
    internal IDisposable? TryBeginStart(Guid appId)
    {
        lock (gate)
        {
            if (IsRestoring(appId)) return null;
            starting[appId] = starting.GetValueOrDefault(appId) + 1;
        }
        return new Held(() => EndStart(appId));
    }

    /// <summary>Held for a whole restore of the app. Throws while the app starts.</summary>
    internal IDisposable BeginRestore(Guid appId)
    {
        lock (gate)
        {
            if (starting.ContainsKey(appId)) throw new InvalidOperationException(StartingText);
            restoring.Add(appId);
        }
        return new Held(() => { lock (gate) restoring.Remove(appId); });
    }

    internal bool IsRestoring(Guid appId)
    {
        lock (gate) return restoring.Contains(appId) || writing?.Invoke(appId) == true;
    }

    private void EndStart(Guid appId)
    {
        lock (gate)
        {
            if (starting[appId] == 1) starting.Remove(appId);
            else starting[appId]--;
        }
    }

    private sealed class Held(Action release) : IDisposable
    {
        private Action? release = release;
        public void Dispose() => Interlocked.Exchange(ref release, null)?.Invoke();
    }
}
