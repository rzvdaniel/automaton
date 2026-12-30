using Microsoft.Extensions.Caching.Memory;

namespace Automaton.Api.Services;

public sealed class AppConnectionLimits(IMemoryCache cache)
{
    internal const int RequestsPerCaller = 20;
    internal const int RequestsOnServer = 200;
    internal const int ChecksAtOnce = 32;
    internal const int WrongPerToken = 30;
    internal const int WrongPerAddress = 300;
    private static readonly TimeSpan CountFor = TimeSpan.FromMinutes(1);

    private readonly TunnelLongLivedLimiter callers = new();
    private readonly SemaphoreSlim checksInTurn = new(8);
    private readonly SemaphoreSlim checksAtOnce = new(ChecksAtOnce);

    public TimeSpan RequestTime { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan CheckAgainEvery { get; init; } = TimeSpan.FromSeconds(5);

    public IDisposable? TryEnterServer() => callers.TryAcquire(Guid.Empty, RequestsOnServer);

    public IDisposable? TryEnterCaller(Guid appId) => callers.TryAcquire(appId, RequestsPerCaller);

    public bool IsBlocked(string address, string tokenHash) => Count(TokenKey(address, tokenHash)) >= WrongPerToken;

    /// <summary>Apps on one machine share an address, so many wrong tokens from it make checks wait their turn and never refuse a right one.</summary>
    public async Task<T> CheckAsync<T>(string address, Func<Task<T>> check, CancellationToken token)
    {
        if (Count(AddressKey(address)) < WrongPerAddress) return await InTurnAsync(checksAtOnce, check, token);
        return await InTurnAsync(checksInTurn, () => InTurnAsync(checksAtOnce, check, token), token);
    }

    private static async Task<T> InTurnAsync<T>(SemaphoreSlim turns, Func<Task<T>> check, CancellationToken token)
    {
        await turns.WaitAsync(token);
        try { return await check(); }
        finally { turns.Release(); }
    }

    /// <returns>True once a minute per address, when it reaches the limit.</returns>
    public bool RecordWrong(string address, string tokenHash)
    {
        if (Count(AddressKey(address)) < WrongPerAddress) Increase(TokenKey(address, tokenHash));
        return Increase(AddressKey(address)) == WrongPerAddress;
    }

    private sealed class Counter { public int Count; }

    private int Count(string key) => cache.TryGetValue(key, out Counter? counter) ? Volatile.Read(ref counter!.Count) : 0;

    private int Increase(string key) => Interlocked.Increment(ref cache.GetOrCreate(key, entry =>
    {
        entry.AbsoluteExpirationRelativeToNow = CountFor;
        return new Counter();
    })!.Count);

    private static string TokenKey(string address, string tokenHash) => $"app-connection-wrong:{address}:{tokenHash}";
    private static string AddressKey(string address) => $"app-connection-wrong:{address}";
}
