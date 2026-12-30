using Automaton.Runner.Console.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Automaton.Runner.Console;

internal static class RunnerExecutionServicesRegistration
{
    public static void Add(IServiceCollection services)
    {
        services.AddSingleton<InfrastructureCommandService>();
        services.AddSingleton<HostContainerExecutionService>();
        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<MachineStaticSitePublisher>(provider,
            (Func<IAppRouteSwitch?>)provider.GetService<AppGatewayService>));
        services.AddSingleton<MachineApplicationStorageCleanup>();
        services.AddSingleton<RunnerSelfUpgradeService>(provider => {
            var configuration = provider.GetRequiredService<ConfigurationService>();
            return new(() => configuration.RunnerId, Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_INSTALLATION_ID"));
        });
        services.AddSingleton<HostCleanupService>(_ => new());
        services.AddSingleton<HostExecService>(_ => new());
        services.AddSingleton<HostBackupService>(provider => new(provider.GetRequiredService<RunnerWorkspaceService>(), logger: provider.GetService<ILogger<HostBackupService>>()));
        services.AddSingleton<AppActionCommandExecutor>();
        services.AddSingleton<MachineActionDependencyPreparer>();
        services.AddSingleton<MachineActionExecutionHandler>();
        services.AddSingleton<HostContainerBuildCleanupService>();
        services.AddSingleton<HostContainerResultNotifier>();
        services.AddSingleton<HostContainerExecutionApiClient>();
        services.AddSingleton<AppVolumeFiles>();
        services.AddSingleton<AppFilesTunnelHandler>();
        services.AddSingleton<RunnerTunnel>();
        services.AddSingleton<IRunnerExecutionExecutor, RunnerExecutionExecutor>();
        services.AddSingleton<RunnerFileTransferExecutor>();
        services.AddSingleton(provider => new RunnerExecutionJournal(provider.GetRequiredService<FileStorageService>().GetRunnerExecutionJournalDirectory()));
        services.AddSingleton<RunnerExecutionProcessor>();
        services.AddSingleton<RunnerExecutionDeliveryHandler>();
        services.AddSingleton<RunnerExecutionQueueConsumer>();
        services.AddHostedService<RunnerExecutionHostedService>();
        services.AddHttpClient<RunnerHostService>();
        services.AddHttpClient(nameof(RunnerStorageTelemetryApiClient))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddHttpClient();
        GatewayCommand.AddGateway(services);
    }
}
