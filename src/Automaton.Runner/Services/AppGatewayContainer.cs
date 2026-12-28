using System.Globalization;
using System.Text.Json;
using Automaton.Core.Models;

namespace Automaton.Runner.Console.Services;

internal sealed record AppGatewayInstance(string Id, string Url, bool Running);

internal sealed record AppGatewaySetup(string Image, string Network, IReadOnlyList<string> Mounts, GatewayFallback Runner);

internal sealed class AppGatewayContainer(
    Func<IReadOnlyList<string>, TimeSpan, CancellationToken, Task<InfrastructureCommandResponse>> execute,
    Func<CancellationToken, Task<AppGatewaySetup?>>? readSetup = null)
{
    public const string RouteFileName = "routes.json";
    private const int StartAttempts = 5;
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    private static string? InstallationId
        => Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_INSTALLATION_ID") is { Length: 35 } id && id.StartsWith("sh_", StringComparison.Ordinal)
            && Guid.TryParseExact(id.AsSpan(3), "N", out _) ? id : null;

    public static string? Name => InstallationId is { } id ? $"automaton-gateway-{id[3..]}" : null;

    private static string RequireName() => Name ?? throw new InvalidOperationException("The Machine Management Runner installation identity is unavailable.");

    private static Dictionary<string, string> Labels() => new(StringComparer.Ordinal)
    {
        ["automaton.managed"] = "true",
        ["automaton.installation-id"] = InstallationId!,
        ["automaton.resource"] = "app-gateway"
    };

    public async Task<AppGatewayInstance?> FindAsync(CancellationToken token)
    {
        var result = await execute(["docker", "container", "inspect", "--format", "{{json .}}", RequireName()], Timeout, token);
        if (!result.Success)
        {
            if (result.Error.Contains("No such container", StringComparison.OrdinalIgnoreCase) || result.Error.Contains("No such object", StringComparison.OrdinalIgnoreCase)) return null;
            throw new InvalidOperationException($"Docker could not inspect the app gateway: {result.Error.Trim()}");
        }
        using var document = JsonDocument.Parse(result.Output);
        var root = document.RootElement;
        var labels = root.GetProperty("Config").GetProperty("Labels").Deserialize<Dictionary<string, string>>() ?? [];
        if (Labels().Any(label => labels.GetValueOrDefault(label.Key) != label.Value))
            throw new InvalidOperationException("A container with the app gateway's name belongs to something else; it was not changed.");
        var binding = root.GetProperty("HostConfig").GetProperty("PortBindings").GetProperty("8080/tcp")[0];
        return new AppGatewayInstance(root.GetProperty("Id").GetString()!,
            $"http://{binding.GetProperty("HostIp").GetString()}:{binding.GetProperty("HostPort").GetString()}",
            root.GetProperty("State").GetProperty("Running").GetBoolean());
    }

    public async Task<AppGatewayInstance?> EnsureAsync(CancellationToken token)
    {
        if (await FindAsync(token) is { } existing)
        {
            if (existing.Running) return existing;
            Require(await execute(["docker", "start", RequireName()], Timeout, token), "start the app gateway");
            return existing with { Running = true };
        }
        if (await (readSetup ?? ReadSetupAsync)(token) is not { } setup) return null;
        for (var attempt = 1; ; attempt++)
        {
            var run = await execute(RunArguments(setup, Random.Shared.Next(20_000, 40_000)), Timeout, token);
            if (run.Success) return await FindAsync(token);
            await RemoveAsync(token);
            if (attempt == StartAttempts || !run.Error.Contains("port", StringComparison.OrdinalIgnoreCase)) Require(run, "create the app gateway");
        }
    }

    public async Task RemoveAsync(CancellationToken token)
    {
        if (await FindAsync(token) is not { } existing) return;
        Require(await execute(["docker", "rm", "--force", existing.Id], Timeout, token), "remove the app gateway");
    }

    private static string RunnerId()
        => Guid.TryParse(Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_ID"), out var id) ? id.ToString("D")
            : throw new InvalidOperationException("The app gateway waits until the Runner knows its identity.");

    private static List<string> RunArguments(AppGatewaySetup setup, int port)
    {
        var arguments = new List<string>
        {
            "docker", "run", "--detach", "--name", RequireName(), "--restart", "unless-stopped",
            "--read-only", "--tmpfs", "/tmp:rw,nosuid,nodev,size=16m", "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--user", "1000",
            "--memory", "512m", "--pids-limit", "512", "--cpus", Math.Min(Environment.ProcessorCount, 2).ToString(CultureInfo.InvariantCulture),
            "--log-driver", "local", "--log-opt", "max-size=10m", "--log-opt", "max-file=3",
            "--workdir", "/app", "--network", setup.Network, "--publish", $"{HostContainerRuntimeEndpoint.GetPrivateRuntimeHostAddress()}:{port}:8080/tcp",
            "--env", RunnerGatewayAccess.SecretEnvironmentVariable,
            "--env", $"{GatewayRouteFile.PathEnvironmentVariable}=/routes/{RouteFileName}"
        };
        foreach (var label in Labels().Append(new("automaton.machine-runner-id", RunnerId()))) arguments.AddRange(["--label", $"{label.Key}={label.Value}"]);
        arguments.AddRange(setup.Mounts);
        arguments.AddRange([setup.Image, "dotnet", "/app/automaton-runner.dll", "gateway"]);
        return arguments;
    }

    private async Task<AppGatewaySetup?> ReadSetupAsync(CancellationToken token)
    {
        if (AppNetworkService.SelfContainer is not { } self || RunnerGatewayAccess.Published() is not { } own
            || !Uri.TryCreate(own.Url, UriKind.Absolute, out var address) || address.HostNameType != UriHostNameType.IPv4) return null;
        var result = await execute(["docker", "container", "inspect", "--format", "{{.Image}} {{.HostConfig.NetworkMode}}", self], Timeout, token);
        Require(result, "inspect the Runner's container");
        var parts = result.Output.Trim().Split(' ');
        if (parts.Length != 2 || parts[1] is "default" or "bridge" or "host" or "none" || parts[1].StartsWith("container:", StringComparison.Ordinal)) return null;
        var mount = $"type=volume,source=automaton-machine-runner-{InstallationId}-workspace,target=/routes,volume-subpath=workspace/runner/gateway,volume-nocopy,readonly";
        return new AppGatewaySetup(parts[0], parts[1], ["--mount", mount], new GatewayFallback(address.Host, address.Port));
    }

    public async Task<GatewayFallback?> RunnerAddressAsync(CancellationToken token) => (await (readSetup ?? ReadSetupAsync)(token))?.Runner;

    private static void Require(InfrastructureCommandResponse result, string action)
    {
        if (!result.Success) throw new InvalidOperationException($"Docker could not {action}: {result.Error.Trim()}");
    }
}
