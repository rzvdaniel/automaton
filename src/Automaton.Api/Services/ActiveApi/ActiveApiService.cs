using System.Runtime.InteropServices;
using DotNetCore.CAP.Processor;
using DotNetCore.CAP.Transport;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Automaton.Api.Services;

public sealed record ActiveApiJob(IHostedService Service);

public sealed record ActiveApiTimings(TimeSpan Check, TimeSpan TakeOver, TimeSpan HandOverPause, TimeSpan Finish, TimeSpan Stop)
{
    public static ActiveApiTimings Default { get; } = new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(25));
}

public sealed class ActiveApiService(
    IEnumerable<ActiveApiJob> jobs,
    ActiveApiLock activeLock,
    ActiveApiMessages messages,
    DeploymentOperationDispatcher deployments,
    IHostApplicationLifetime lifetime,
    ActiveApiTimings timings,
    ILogger<ActiveApiService> logger) : BackgroundService
{
    private const PosixSignal UserSignal1 = (PosixSignal)10;
    private readonly IReadOnlyList<IHostedService> services = jobs.Select(job => job.Service).ToList();
    private bool stopped = true;
    private bool clean;
    private TaskCompletionSource handOver = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private DateTime activeSince;

    public bool IsActive { get; private set; }

    public bool MayStartLongWork => IsActive && !handOver.Task.IsCompleted;

    public bool MayKeepAnswers => MayStartLongWork && DateTime.UtcNow - activeSince >= timings.TakeOver;

    public void HandOver() => handOver.TrySetResult();

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await messages.StartSendingAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var signal = OperatingSystem.IsLinux() ? PosixSignalRegistration.Create(UserSignal1, context =>
        {
            context.Cancel = true;
            HandOver();
        }) : null;
        try
        {
            while (true)
            {
                await BecomeActiveAsync(stoppingToken);
                var pause = await WorkAsync(stoppingToken);
                stoppingToken.ThrowIfCancellationRequested();
                await messages.StartSendingAsync(stoppingToken);
                await Task.Delay(pause, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            logger.LogDebug("The API stops its background work");
        }
        catch (Exception exception)
        {
            logger.LogCritical(exception, "Background work cannot go on; the API stops");
            lifetime.StopApplication();
        }
        finally { if (stopped) await activeLock.ReleaseAsync(clean); }
    }

    private async Task BecomeActiveAsync(CancellationToken token)
    {
        var waited = false;
        while (true)
        {
            if (await TryAcquireAsync(token))
            {
                if (activeLock.PreviousStoppedCleanly) return;
                logger.LogInformation("The last API did not stop its background work cleanly; waiting {Wait}", timings.TakeOver);
                await Task.Delay(timings.TakeOver, token);
                if (await activeLock.IsHeldAsync(token)) return;
            }
            if (!waited) logger.LogInformation("Another API does the background work; this one waits for it");
            waited = true;
            await Task.Delay(TimeSpan.FromSeconds(1), token);
        }
    }

    private async Task<bool> TryAcquireAsync(CancellationToken token)
    {
        try { return await activeLock.TryAcquireAsync(token); }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The lock for background work could not be read");
            return false;
        }
    }

    private async Task<TimeSpan> WorkAsync(CancellationToken stoppingToken)
    {
        handOver = new(TaskCreationOptions.RunContinuationsAsynchronously);
        messages.StopSending();
        using var work = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        try
        {
            stopped = false;
            foreach (var service in services) await service.StartAsync(work.Token);
            (activeSince, IsActive) = (DateTime.UtcNow, true);
            logger.LogInformation("This API does the background work");
            await WatchAsync(stoppingToken);
        }
        finally
        {
            IsActive = false;
            await work.CancelAsync();
            clean = stopped = await StopAsync();
        }
        if (!stopped) await Task.Delay(Timeout.Infinite, stoppingToken);
        stoppingToken.ThrowIfCancellationRequested();
        var handedOver = handOver.Task.IsCompleted;
        await activeLock.ReleaseAsync(clean);
        clean = false;
        logger.LogInformation("This API stopped the background work");
        return handedOver ? timings.HandOverPause : TimeSpan.Zero;
    }

    private async Task WatchAsync(CancellationToken token)
    {
        Task? finishing = null;
        var reported = new HashSet<BackgroundService>();
        while (finishing is not { IsCompleted: true })
        {
            await Task.WhenAny(finishing ?? handOver.Task, Task.Delay(timings.Check, token));
            token.ThrowIfCancellationRequested();
            if (!await activeLock.IsHeldAsync(token))
            {
                logger.LogWarning("This API lost the lock for background work");
                return;
            }
            foreach (var failed in services.OfType<BackgroundService>().Where(service => service.ExecuteTask is { IsFaulted: true } && reported.Add(service)))
                logger.LogError(failed.ExecuteTask!.Exception, "Background service {Service} failed", failed.GetType().Name);
            if (handOver.Task.IsCompleted) finishing ??= FinishAsync(token);
        }
    }

    private async Task FinishAsync(CancellationToken token)
    {
        await RunnerExecutionOperationService.FinishHostCommandsAsync(token);
        await deployments.FinishRunningAsync(timings.Finish, token);
        await RunnerExecutionOperationService.FinishHostCommandsAsync(token);
    }

    private async Task<bool> StopAsync()
    {
        using var limit = new CancellationTokenSource(timings.Stop);
        await Task.WhenAll(services.Select(service => StopAsync(service, limit.Token)));
        messages.StopReceiving();
        if (!limit.IsCancellationRequested && services.OfType<BackgroundService>().All(service => service.ExecuteTask is null or { IsCompleted: true })) return true;
        logger.LogCritical("Background work did not stop in time; the API stops and keeps the lock until then");
        lifetime.StopApplication();
        return false;
    }

    private async Task StopAsync(IHostedService service, CancellationToken token)
    {
        try { await service.StopAsync(token); }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Background service {Service} did not stop cleanly", service.GetType().Name);
        }
    }
}

public static class ActiveApiRegistration
{
    internal static readonly string[] OnEveryApi =
        ["LogForwardingService", "DataProtectionHostedService", "HealthCheckPublisherHostedService"];

    public static IServiceCollection AddActiveApi(this IServiceCollection services, string connectionString)
    {
        foreach (var descriptor in services.Where(item => item.ServiceType == typeof(IHostedService) && !item.IsKeyedService
            && !OnEveryApi.Contains(item.ImplementationType?.Name)).ToList())
        {
            services.Remove(descriptor);
            services.AddSingleton(provider => new ActiveApiJob((IHostedService)(descriptor.ImplementationInstance
                ?? descriptor.ImplementationFactory?.Invoke(provider)
                ?? ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType!))));
        }
        services.AddSingleton(provider => new ActiveApiLock(connectionString, provider.GetRequiredService<ILogger<ActiveApiLock>>()));
        services.AddSingleton<ActiveApiMessages>();
        services.Replace(ServiceDescriptor.Singleton<IDispatcher>(provider => new HoldingDispatcher(
            ActivatorUtilities.CreateInstance<Dispatcher>(provider), TimeProvider.System, provider.GetRequiredService<ILogger<HoldingDispatcher>>())));
        services.AddSingleton(ActiveApiTimings.Default);
        services.AddSingleton<ActiveApiService>();
        services.AddHostedService(provider => provider.GetRequiredService<ActiveApiService>());
        return services;
    }
}
