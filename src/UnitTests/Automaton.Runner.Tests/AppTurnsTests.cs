using Automaton.Runner.Console.Services;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

[TestFixture]
public sealed class AppTurnsTests
{
    private readonly Guid app = Guid.NewGuid(), target = Guid.NewGuid();
    private int missed;
    private AppTurns turns = null!;

    [SetUp]
    public void SetUp() => (missed, turns) = (0, new AppTurns(() => missed++));

    [Test]
    public async Task AnOperationInterruptsARetryOfItsAppAndTheRetryIsAskedForAfterTheLastOne()
    {
        var retryEnds = new TaskCompletionSource();
        var order = new List<string>();
        var retry = turns.TryRetryAsync(app, target, async token =>
        {
            await Task.Delay(Timeout.Infinite, token).ContinueWith(_ => { }, TaskScheduler.Default);
            await retryEnds.Task;
            order.Add("retry ended");
            token.ThrowIfCancellationRequested();
        }, CancellationToken.None);
        var firstEnds = new TaskCompletionSource();
        var first = turns.RunAsync(app, target, async _ => { order.Add("first"); await firstEnds.Task; return 1; }, CancellationToken.None);
        var second = turns.RunAsync(app, target, _ => { order.Add("second"); return Task.FromResult(2); }, CancellationToken.None);
        Assert.That(await turns.RunAsync(Guid.NewGuid(), target, _ => Task.FromResult(3), CancellationToken.None), Is.EqualTo(3), "another app is not held up");
        Assert.That(order, Is.Empty);

        retryEnds.SetResult();
        Assert.That(await retry, Is.False);
        firstEnds.SetResult();
        Assert.That((await first, await second), Is.EqualTo((1, 2)));
        Assert.That(order, Is.EqualTo(new[] { "retry ended", "first", "second" }));
        Assert.That(missed, Is.EqualTo(1));
    }

    [Test]
    public async Task ARetryLeavesABusyAppAloneAndAFailedOperationStillFreesTheApp()
    {
        var ends = new TaskCompletionSource<int>();
        var operation = turns.RunAsync(app, target, _ => ends.Task, CancellationToken.None);
        Assert.That(await turns.TryRetryAsync(app, target, _ => throw new AssertionException("must not run"), CancellationToken.None), Is.False);
        Assert.That(missed, Is.Zero);

        ends.SetException(new InvalidOperationException("no"));
        Assert.ThrowsAsync<InvalidOperationException>(() => operation);
        Assert.That(missed, Is.EqualTo(1));
        Assert.That(await turns.TryRetryAsync(app, target, _ => Task.CompletedTask, CancellationToken.None), Is.True);
    }

    [Test]
    public async Task TheRetryIsAskedForAlsoWhenTheOperationThatInterruptedItGaveUpWaiting()
    {
        var retryEnds = new TaskCompletionSource();
        var retry = turns.TryRetryAsync(app, target, async token => { await retryEnds.Task; token.ThrowIfCancellationRequested(); }, CancellationToken.None);
        using var superseded = new CancellationTokenSource();
        var operation = turns.RunAsync(app, target, _ => Task.FromResult(1), superseded.Token);
        superseded.Cancel();
        Assert.CatchAsync<OperationCanceledException>(() => operation);
        Assert.That(missed, Is.Zero);

        retryEnds.SetResult();
        Assert.That(await retry, Is.False);
        Assert.That(missed, Is.EqualTo(1));
    }

    [Test]
    public async Task AStopInterruptsWhatRunsAndWhatWaitsButNotAnotherStop()
    {
        var hangs = turns.RunAsync(app, target, async token => { await Task.Delay(Timeout.Infinite, token); return 1; }, CancellationToken.None);
        var waits = turns.RunAsync(app, target, _ => Task.FromResult(2), CancellationToken.None);
        var ends = new TaskCompletionSource<int>();
        var stop = turns.InterruptAndRunAsync(app, target, () => ends.Task);
        var secondStop = turns.InterruptAndRunAsync(app, target, () => Task.FromResult(4));
        var after = turns.RunAsync(app, target, _ => Task.FromResult(5), CancellationToken.None);

        Assert.CatchAsync<OperationCanceledException>(() => hangs);
        Assert.CatchAsync<OperationCanceledException>(() => waits);
        ends.SetResult(3);
        Assert.That((await stop, await secondStop, await after), Is.EqualTo((3, 4, 5)));
    }

    [Test]
    public void AStoppingRunnerEndsTheRetry()
    {
        using var stop = new CancellationTokenSource();
        var retry = turns.TryRetryAsync(app, target, token => Task.Delay(Timeout.Infinite, token), stop.Token);
        stop.Cancel();
        Assert.CatchAsync<OperationCanceledException>(() => retry);
    }
}
