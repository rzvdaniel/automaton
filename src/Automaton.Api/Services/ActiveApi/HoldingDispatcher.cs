using System.Collections.Concurrent;
using DotNetCore.CAP.Internal;
using DotNetCore.CAP.Persistence;
using DotNetCore.CAP.Transport;

namespace Automaton.Api.Services;

/// <summary>CAP sends a message that is published while it is stopped only after about four minutes; this sends it as soon as CAP runs again.</summary>
public sealed class HoldingDispatcher(IDispatcher inner) : IDispatcher
{
    private static readonly TimeSpan RetriedByCap = TimeSpan.FromMinutes(3);
    private readonly ConcurrentQueue<(MediumMessage Message, DateTime HeldAt)> held = new();
    private volatile Run? run;

    private sealed record Run(CancellationToken Stopping);

    private bool IsRunning => run is { Stopping.IsCancellationRequested: false };

    public async ValueTask StartAsync(CancellationToken stoppingToken)
    {
        await inner.StartAsync(stoppingToken);
        run = new Run(stoppingToken);
        await SendHeldAsync();
    }

    public async ValueTask EnqueueToPublish(MediumMessage message)
    {
        if (IsRunning)
        {
            await inner.EnqueueToPublish(message);
            return;
        }
        held.Enqueue((message, DateTime.UtcNow));
        await SendHeldAsync();
    }

    private async Task SendHeldAsync()
    {
        while (IsRunning && held.TryDequeue(out var next))
            if (DateTime.UtcNow - next.HeldAt < RetriedByCap) await inner.EnqueueToPublish(next.Message);
    }

    public ValueTask EnqueueToExecute(MediumMessage message, ConsumerExecutorDescriptor? descriptor = null)
        => inner.EnqueueToExecute(message, descriptor);

    public Task EnqueueToScheduler(MediumMessage message, DateTime publishTime, object? transaction = null)
        => inner.EnqueueToScheduler(message, publishTime, transaction);

    public void Dispose() => inner.Dispose();
}
