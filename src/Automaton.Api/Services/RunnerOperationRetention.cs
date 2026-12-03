using Automaton.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services;

/// <summary>
/// Deletes Runner operations that finished more than an hour ago, at most once an hour, when a new operation is queued.
/// Unfinished operations stay. Registered once per process so the hour is counted for the whole server.
/// </summary>
public sealed class RunnerOperationRetention
{
    public static readonly TimeSpan KeepFinishedFor = TimeSpan.FromHours(1);
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private readonly object gate = new();
    private DateTime lastRunUtc = DateTime.MinValue;

    /// <summary>A failed cleanup is logged and never stops the operation being queued.</summary>
    public async Task CleanupAsync(ApplicationDbContext db, ILogger? logger, CancellationToken token)
    {
        var now = DateTime.UtcNow;
        lock (gate)
        {
            if (now - lastRunUtc < Interval) return;
            lastRunUtc = now;
        }
        try
        {
            var cutoff = now - KeepFinishedFor;
            var old = db.RunnerExecutionOperations.Where(o => o.CompletedAtUtc != null && o.CompletedAtUtc < cutoff);
            if (db.Database.IsRelational()) { await old.ExecuteDeleteAsync(token); return; }
            db.RunnerExecutionOperations.RemoveRange(await old.ToListAsync(token));
            await db.SaveChangesAsync(token);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger?.LogWarning(error, "Could not delete finished Runner operations.");
        }
    }
}
