using System.CommandLine;
using System.CommandLine.Invocation;
using Automaton.Runner.Console.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;

namespace Automaton.Runner.Console;

internal static class GatewayCommand
{
    public static Command Create()
    {
        var command = new Command("gateway", "Carry app traffic by the Runner's route file, and nothing else");
        command.SetHandler(async (InvocationContext context) =>
        {
            if (Problem() is { } problem)
            {
                System.Console.Error.WriteLine(problem);
                context.ExitCode = 1;
                return;
            }
            using var host = CreateHost(GatewayRouteFile.ConfiguredPath!);
            await host.RunAsync(context.GetCancellationToken());
        });
        return command;
    }

    internal static string? Problem()
        => GatewayRouteFile.ConfiguredPath is null ? $"{GatewayRouteFile.PathEnvironmentVariable} must name the route file."
            : RunnerGatewayAccess.Secret is null ? $"{RunnerGatewayAccess.SecretEnvironmentVariable} must be set: the gateway answers nobody without it."
            : null;

    internal static IHost CreateHost(string path)
        => Host.CreateDefaultBuilder()
            .UseSerilog()
            .ConfigureServices(services =>
            {
                services.AddSingleton<RunnerRuntimeRegistry>();
                services.AddSingleton(provider => new GatewayRouteLoader(path,
                    provider.GetRequiredService<RunnerRuntimeRegistry>(), provider.GetRequiredService<ILogger<GatewayRouteLoader>>()));
                services.AddHostedService(provider => provider.GetRequiredService<GatewayRouteLoader>());
                AddGateway(services);
                services.AddHostedService(provider => provider.GetRequiredService<RunnerRuntimeGatewayService>());
                services.AddHostedService(provider => new GatewayTunnel(new GatewayTunnelFile(Path.GetDirectoryName(Path.GetFullPath(path))!),
                    provider.GetRequiredService<GatewayRouteLoader>(), provider.GetRequiredService<ILogger<GatewayTunnel>>()));
            })
            .Build();

    internal static void AddGateway(IServiceCollection services)
        => services.AddHttpClient<RunnerRuntimeGatewayService>()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
}
