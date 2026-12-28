using Automaton.Core.Models;
using Automaton.Runner.Console.Models;
using Automaton.Runner.Console.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Automaton.Runner.Console;

internal static class RunnerRuntimeServicesRegistration
{
    public static void Add(IServiceCollection services)
    {
        services.AddSingleton<RunnerRuntimeRegistry>();
        services.AddSingleton<IApplicationContainerRuntime>(RunnerApplicationContainerRuntimeFactory.Create);
        services.AddSingleton<IRunnerApplicationBuildExecutor, RunnerApplicationBuildExecutor>();
        services.AddSingleton<IRuntimeSecretSource, RunnerRuntimeSecretSource>();
        services.AddSingleton<RunnerRuntimeContainerManager>();
        services.AddSingleton<IAppRuntimeProcessManager>(provider => provider.GetRequiredService<RunnerRuntimeContainerManager>());
        services.AddSingleton<IRuntimePortRefresher>(provider => provider.GetRequiredService<RunnerRuntimeContainerManager>());
        services.AddHostedService<RunnerRuntimeContainerHostedService>();
        if (GatewayRouteFile.ConfiguredPath is { } routeFile)
            services.AddHostedService(provider => new GatewayRouteWriter(routeFile, provider.GetRequiredService<RunnerRuntimeRegistry>(),
                provider.GetRequiredService<RunnerRuntimeContainerManager>().IsRecoveryPending, provider.GetRequiredService<ILogger<GatewayRouteWriter>>()));
        services.AddSingleton<RunnerRuntimeProcessManager>();
        services.AddSingleton<HubService>();
        services.AddSingleton<IRuntimeTunnelReconnectRequester>(provider => provider.GetRequiredService<HubService>());
        services.AddSingleton<RunnerStorageTelemetryApiClient>();
        services.AddHostedService<StorageTelemetryBackgroundService>();
        services.AddSingleton<AppDiskMeasurer>();
        services.AddSingleton<HostHealthCollector>();
        services.AddHostedService<HostHealthBackgroundService>();
        services.AddHostedService<DockerSocketWatchdogService>();
        services.AddHostedService(provider => provider.GetRequiredService<RunnerRuntimeGatewayService>());
    }
}
