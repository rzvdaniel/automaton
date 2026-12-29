using Automaton.Api.Services;
using DotNetCore.CAP.Internal;
using DotNetCore.CAP.Persistence;
using DotNetCore.CAP.Transport;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class HoldingDispatcherTests
{
    [Test]
    public async Task AMessagePublishedWhileCapIsStoppedIsSentWhenItStarts()
    {
        var cap = new Cap();
        using var dispatcher = new HoldingDispatcher(cap);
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

    private static MediumMessage Message(string id) => new() { DbId = id, Origin = null!, Content = "" };

    private sealed class Cap : IDispatcher
    {
        public List<string> Sent { get; } = [];
        public ValueTask StartAsync(CancellationToken stoppingToken) => ValueTask.CompletedTask;
        public ValueTask EnqueueToPublish(MediumMessage message) { Sent.Add(message.DbId); return ValueTask.CompletedTask; }
        public ValueTask EnqueueToExecute(MediumMessage message, ConsumerExecutorDescriptor? descriptor = null) => ValueTask.CompletedTask;
        public Task EnqueueToScheduler(MediumMessage message, DateTime publishTime, object? transaction = null) => Task.CompletedTask;
        public void Dispose() { }
    }
}
