using Automaton.Api.Services;
using DotNetCore.CAP.Internal;
using DotNetCore.CAP.Persistence;
using DotNetCore.CAP.Transport;
using Microsoft.Extensions.Logging.Abstractions;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class HoldingDispatcherTests
{
    [Test]
    public async Task AMessagePublishedWhileCapIsStoppedIsSentWhenItStarts()
    {
        var cap = new Cap();
        using var dispatcher = new HoldingDispatcher(cap, TimeProvider.System, NullLogger<HoldingDispatcher>.Instance);
        await dispatcher.EnqueueToPublish(Message("before the start"));
        Assert.That(cap.Sent, Is.Empty);

        using (var first = new CancellationTokenSource())
        {
            await dispatcher.StartAsync(first.Token);
            await dispatcher.EnqueueToPublish(Message("running"));
            await first.CancelAsync();
        }
        await dispatcher.EnqueueToPublish(Message("during the hand-over"));
        Assert.That(cap.Sent, Is.EqualTo(new[] { "before the start", "running" }));

        await dispatcher.StartAsync(CancellationToken.None);
        Assert.That(cap.Sent, Is.EqualTo(new[] { "before the start", "running", "during the hand-over" }));
    }

    [Test]
    public async Task AFailedMessageDoesNotStopTheOthersAndAnOldOneIsLeftToCap()
    {
        var (cap, clock) = (new Cap { Fails = "broken" }, new Clock());
        using var dispatcher = new HoldingDispatcher(cap, clock, NullLogger<HoldingDispatcher>.Instance);
        await dispatcher.EnqueueToPublish(Message("old"));
        clock.Now += TimeSpan.FromMinutes(3);
        await dispatcher.EnqueueToPublish(Message("broken"));
        await dispatcher.EnqueueToPublish(Message("new"));

        await dispatcher.StartAsync(CancellationToken.None);
        Assert.That(cap.Sent, Is.EqualTo(new[] { "new" }));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static MediumMessage Message(string id) => new() { DbId = id, Origin = null!, Content = "" };

    private sealed class Cap : IDispatcher
    {
        public List<string> Sent { get; } = [];
        public string? Fails { get; init; }
        public ValueTask StartAsync(CancellationToken stoppingToken) => ValueTask.CompletedTask;
        public ValueTask EnqueueToPublish(MediumMessage message) 
        {
            if (message.DbId == Fails) throw new InvalidOperationException("broken");
            Sent.Add(message.DbId);
            return ValueTask.CompletedTask;
        }
        public ValueTask EnqueueToExecute(MediumMessage message, ConsumerExecutorDescriptor? descriptor = null) => ValueTask.CompletedTask;
        public Task EnqueueToScheduler(MediumMessage message, DateTime publishTime, object? transaction = null) => Task.CompletedTask;
        public void Dispose() { }
    }
}
