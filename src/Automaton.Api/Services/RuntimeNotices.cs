using System.Collections.Concurrent;

namespace Automaton.Api.Services;

public static class RuntimeNotices
{
    private const int MaximumLength = 500;
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(3);
    private static readonly ConcurrentDictionary<Guid, (string Text, DateTimeOffset At)> Notices = new();

    public static void Set(Guid targetId, string? notice, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(notice)) Notices.TryRemove(targetId, out _);
        else Notices[targetId] = (notice.Length <= MaximumLength ? notice : notice[..MaximumLength], now);
    }

    public static string? Get(Guid targetId, DateTimeOffset now)
        => Notices.TryGetValue(targetId, out var notice) && now - notice.At <= Lifetime ? notice.Text : null;
}
