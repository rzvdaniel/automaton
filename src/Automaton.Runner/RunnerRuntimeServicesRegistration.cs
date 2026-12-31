using Automaton.Core.Models;
using Automaton.Runner.Console.Models;
using Automaton.Runner.Console.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Automaton.Runner.Console;

internal static class RunnerRuntimeServicesRegistration
{
    private static string RouteFile(IServiceProvider provider)
        => Path.Combine(provider.GetRequiredService<RunnerWorkspaceService>().RunnerRoot, "gateway", AppGatewayContainer.RouteFileName);

    private static AppGatewayService CreateAppGateway(IServiceProvider provider)
    {
        var docker = provider.GetRequiredService<InfrastructureCommandService>();
        var logger = provider.GetRequiredService<ILogger<AppGatewayService>>();
        var file = RouteFile(provider);
        return new AppGatewayService(
            new AppGatewayContainer(docker.ExecuteTypedDockerAsync),
            new GatewayRouteWriter(file, provider.GetRequiredService<RunnerRuntimeRegistry>(), provider.GetRequiredService<RunnerRuntimeContainerManager>().IsRecoveryPending, logger,
                provider.GetRequiredService<MachineStaticSitePublisher>().ReadPublished),
            new AppNetworkService(docker.ExecuteTypedDockerAsync, runnerContainer: AppNetworkService.SelfContainer),
            token => provider.GetRequiredService<HubService>().ReportRuntimeGatewayAsync(token), logger);
    }

    public static void Add(IServiceCollection services)
    {
        services.AddSingleton<RunnerRuntimeRegistry>();
        services.AddSingleton<IApplicationContainerRuntime>(RunnerApplicationContainerRuntimeFactory.Create);
        services.AddSingleton<IRunnerApplicationBuildExecutor, RunnerApplicationBuildExecutor>();
        services.AddSingleton<IRuntimeSecretSource, RunnerRuntimeSecretSource>();
        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<RunnerRuntimeContainerManager>(provider,
            (Func<IAppRouteSwitch?>)provider.GetService<AppGatewayService>));
        services.AddSingleton<IAppRuntimeProcessManager>(provider => provider.GetRequiredService<RunnerRuntimeContainerManager>());
        services.AddSingleton<IRuntimePortRefresher>(provider => provider.GetRequiredService<RunnerRuntimeContainerManager>());
        services.AddHostedService<InterruptedBackupHostedService>();
        services.AddHostedService<RunnerRuntimeContainerHostedService>();
        services.AddSingleton(CreateAppGateway);
        services.AddSingleton(provider => new AppGatewayReport(new GatewayTunnelFile(Path.GetDirectoryName(RouteFile(provider))!),
            () => provider.GetRequiredService<AppGatewayService>().CurrentId, Serilog.Log.ForContext<AppGatewayReport>()));
        services.AddHostedService(provider => provider.GetRequiredService<AppGatewayService>());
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
