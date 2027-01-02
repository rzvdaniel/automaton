using System.Diagnostics;
using System.Threading.RateLimiting;

namespace Automaton.Api.Security;

/// <summary>.NET's fixed window limiter reports the whole window as the waiting time; this one reports what is left of it.</summary>
internal sealed class FixedWindowWithTimeLeft(FixedWindowRateLimiterOptions options) : ReplenishingRateLimiter
{
    private readonly FixedWindowRateLimiter inner = new(options);
    private long windowStart = Stopwatch.GetTimestamp();

    public override TimeSpan? IdleDuration => inner.IdleDuration;
    public override bool IsAutoReplenishing => inner.IsAutoReplenishing;
    public override TimeSpan ReplenishmentPeriod => inner.ReplenishmentPeriod;
    public override RateLimiterStatistics? GetStatistics() => inner.GetStatistics();

    public override bool TryReplenish()
    {
        if (TimeLeft() <= TimeSpan.Zero) Interlocked.Exchange(ref windowStart, Stopwatch.GetTimestamp());
        return inner.TryReplenish();
    }

    private TimeSpan TimeLeft() => options.Window - Stopwatch.GetElapsedTime(Interlocked.Read(ref windowStart));

    protected override RateLimitLease AttemptAcquireCore(int permitCount) => WithTimeLeft(inner.AttemptAcquire(permitCount));

    protected override async ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken)
        => WithTimeLeft(await inner.AcquireAsync(permitCount, cancellationToken));

    private RateLimitLease WithTimeLeft(RateLimitLease lease) => lease.IsAcquired ? lease : new RefusedLease(lease, TimeLeft());

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
    }

    private sealed class RefusedLease(RateLimitLease refused, TimeSpan left) : RateLimitLease
    {
        public override bool IsAcquired => false;
        public override IEnumerable<string> MetadataNames => refused.MetadataNames;

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            if (metadataName != MetadataName.RetryAfter.Name) return refused.TryGetMetadata(metadataName, out metadata);
            metadata = left;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) refused.Dispose();
        }
    }
}
