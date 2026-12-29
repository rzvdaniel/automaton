using DotNetCore.CAP;
using DotNetCore.CAP.Internal;
using DotNetCore.CAP.Persistence;
using DotNetCore.CAP.Transport;

namespace Automaton.Api.Services;

public class ActiveApiMessages(IServiceProvider services, ILogger<ActiveApiMessages> logger) : IDisposable
{
    private CancellationTokenSource? sending;

    public virtual async Task StartSendingAsync(CancellationToken token)
    {
        StopSending();
        await services.GetRequiredService<IBootstrapper>().DisposeAsync();
        try { await services.GetRequiredService<IStorageInitializer>().InitializeAsync(token); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "The message tables could not be prepared");
        }
        sending = new CancellationTokenSource();
        await services.GetRequiredService<IDispatcher>().StartAsync(sending.Token);
    }

    // After a reconnect CAP's own stop no longer reaches its consumers, and Pulse is not part of the interface.
    public virtual void StopReceiving()
    {
        var consumers = services.GetRequiredService<IConsumerRegister>();
        var pulse = consumers.GetType().GetMethod("Pulse") ?? throw new MissingMethodException(consumers.GetType().Name, "Pulse");
        try { pulse.CreateDelegate<Action>(consumers)(); }
        catch (ObjectDisposedException) { logger.LogDebug("The message consumers had already stopped"); }
    }

    public virtual void StopSending()
    {
        sending?.Cancel();
        sending?.Dispose();
        sending = null;
    }

    public void Dispose()
    {
        StopSending();
        GC.SuppressFinalize(this);
    }
}
