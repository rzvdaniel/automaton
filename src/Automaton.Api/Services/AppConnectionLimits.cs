using Microsoft.Extensions.Caching.Memory;

namespace Automaton.Api.Services;

public sealed class AppConnectionLimits(IMemoryCache cache)
{
    internal const int RequestsPerCaller = 20;
    internal const int RequestsOnServer = 200;
    internal const int WrongPerToken = 30;
    internal const int WrongPerAddress = 300;
    private static readonly TimeSpan CountFor = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RememberAccepted = TimeSpan.FromMinutes(5);

    private readonly TunnelLongLivedLimiter callers = new();

    public TimeSpan RequestTime { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan CheckAgainEvery { get; init; } = TimeSpan.FromSeconds(5);

    public IDisposable? TryEnterServer() => callers.TryAcquire(Guid.Empty, RequestsOnServer);

    public IDisposable? TryEnterCaller(Guid appId) => callers.TryAcquire(appId, RequestsPerCaller);

    /// <summary>One app that repeats an old token stops only itself; others behind the same address go on.</summary>
    public bool IsBlocked(string address, string tokenHash)
        => Count(TokenKey(address, tokenHash)) >= WrongPerToken
            || Count(AddressKey(address)) >= WrongPerAddress && !cache.TryGetValue(AcceptedKey(tokenHash), out _);

    public void RecordWrong(string address, string tokenHash)
    {
        Increase(TokenKey(address, tokenHash));
        Increase(AddressKey(address));
    }

    public void RecordAccepted(string tokenHash) => cache.Set(AcceptedKey(tokenHash), true, RememberAccepted);

    private sealed class Counter { public int Count; }

    private int Count(string key) => cache.TryGetValue(key, out Counter? counter) ? Volatile.Read(ref counter!.Count) : 0;

    private void Increase(string key) => Interlocked.Increment(ref cache.GetOrCreate(key, entry =>
    {
        entry.AbsoluteExpirationRelativeToNow = CountFor;
        return new Counter();
    })!.Count);

    private static string TokenKey(string address, string tokenHash) => $"app-connection-wrong:{address}:{tokenHash}";
    private static string AddressKey(string address) => $"app-connection-wrong:{address}";
    private static string AcceptedKey(string tokenHash) => $"app-connection-accepted:{tokenHash}";
}
