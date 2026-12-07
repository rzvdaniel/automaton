using System.Collections.Concurrent;

namespace Automaton.Api.Services;

public sealed class TwoFactorUserRateLimiter(TimeProvider clock)
{
    private const int Limit = 10;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<Guid, (DateTime Start, int Count)> windows = new();

    public bool TryAcquire(Guid userId)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var allowed = true;
        windows.AddOrUpdate(userId, _ => (now, 1), (_, current) =>
        {
            if (now - current.Start >= Window)
                return (now, 1);
            allowed = current.Count < Limit;
            return (current.Start, current.Count + 1);
        });
        return allowed;
    }
}
