using System.Collections.Concurrent;

namespace Automaton.Runner.Console.Services;

/// <summary>One operation at a time on an app's containers and saved details. A background retry steps aside for any other operation.</summary>
internal sealed class AppTurns(Action retryMissed)
{
    private readonly ConcurrentDictionary<DeploymentRuntimeKey, Turn> turns = new();

    public async Task<T> RunAsync<T>(Guid appId, Guid targetId, Func<Task<T>> work, CancellationToken cancellationToken)
    {
        var turn = turns.GetOrAdd(new(appId, targetId), _ => new());
        lock (turn)
        {
            turn.Waiting++;
            _ = turn.Retry?.CancelAsync();
        }
        try
        {
            await turn.Free.WaitAsync(cancellationToken);
            try { return await work(); }
            finally { turn.Free.Release(); }
        }
        finally
        {
            bool missed;
            lock (turn)
            {
                missed = --turn.Waiting == 0 && turn.RetryMissed;
                if (missed) turn.RetryMissed = false;
            }
            if (missed) retryMissed();
        }
    }

    /// <summary>False when another operation has the app or asked for it; <c>retryMissed</c> is called when that one ends.</summary>
    public async Task<bool> TryRetryAsync(Guid appId, Guid targetId, Func<CancellationToken, Task> retry, CancellationToken cancellationToken)
    {
        var turn = turns.GetOrAdd(new(appId, targetId), _ => new());
        var interrupt = new CancellationTokenSource();
        lock (turn)
        {
            if (turn.Waiting > 0 || !turn.Free.Wait(0, CancellationToken.None))
            {
                turn.RetryMissed = true;
                return false;
            }
            turn.Retry = interrupt;
        }
        using var stopping = cancellationToken.Register(interrupt.Cancel);
        try
        {
            await retry(interrupt.Token);
            return true;
        }
        catch (Exception) when (interrupt.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            lock (turn) turn.RetryMissed = true;
            return false;
        }
        finally
        {
            lock (turn) turn.Retry = null;
            turn.Free.Release();
        }
    }

    private sealed class Turn
    {
        public SemaphoreSlim Free { get; } = new(1, 1);
        public int Waiting { get; set; }
        public CancellationTokenSource? Retry { get; set; }
        public bool RetryMissed { get; set; }
    }
}
