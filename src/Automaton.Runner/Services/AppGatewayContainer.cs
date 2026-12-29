using System.Globalization;
using System.Text.Json;
using Automaton.Core.Models;

namespace Automaton.Runner.Console.Services;

internal sealed record AppGatewayInstance(string Id, string Name, string Image, string Url, string CheckUrl, bool Running);

internal sealed record AppGatewaySetup(string Image, string Network, IReadOnlyList<string> Mounts, GatewayFallback Runner, string? ImageId = null);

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

    public static string NextName => $"{RequireName()}-next";

    public static string PreviousName => $"{RequireName()}-previous";

    public static string[] AllNames => Name is { } name ? [name, $"{name}-next", $"{name}-previous"] : [];

    internal bool CheckPublishedAddress { get; init; }

    public static string RequireName() => Name ?? throw new InvalidOperationException("The Machine Management Runner installation identity is unavailable.");

    private static Dictionary<string, string> Labels() => new(StringComparer.Ordinal)
    {
        ["automaton.managed"] = "true",
        ["automaton.installation-id"] = InstallationId!,
        ["automaton.resource"] = "app-gateway"
    };

    public async Task<AppGatewayInstance?> FindAsync(string name, CancellationToken token)
    {
        var result = await execute(["docker", "container", "inspect", "--format", "{{json .}}", name], Timeout, token);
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
        var network = root.GetProperty("HostConfig").GetProperty("NetworkMode").GetString()!;
        var address = root.GetProperty("NetworkSettings").GetProperty("Networks").TryGetProperty(network, out var own) ? own.GetProperty("IPAddress").GetString() : null;
        var url = $"http://{binding.GetProperty("HostIp").GetString()}:{binding.GetProperty("HostPort").GetString()}";
        return new AppGatewayInstance(root.GetProperty("Id").GetString()!, name, root.GetProperty("Image").GetString()!, url,
            CheckPublishedAddress ? url : $"http://{address}:8080",
            root.GetProperty("State").GetProperty("Running").GetBoolean());
    }

    public async Task<AppGatewayInstance?> EnsureAsync(string name, CancellationToken token)
    {
        if (await FindAsync(name, token) is { } existing)
        {
            if (existing.Running) return existing;
            Require(await execute(["docker", "start", name], Timeout, token), "start the app gateway");
            return await FindAsync(name, token);
        }
        if (await SetupAsync(token) is not { } setup) return null;
        for (var attempt = 1; ; attempt++)
        {
            var run = await execute(RunArguments(name, setup, Random.Shared.Next(20_000, 40_000)), Timeout, token);
            if (run.Success) return await FindAsync(name, token);
            await RemoveAsync(name, token);
            if (attempt == StartAttempts || !run.Error.Contains("port", StringComparison.OrdinalIgnoreCase)) Require(run, "create the app gateway");
        }
    }

    public async Task RemoveAsync(string name, CancellationToken token)
    {
        if (await FindAsync(name, token) is not { } existing) return;
        Require(await execute(["docker", "rm", "--force", existing.Id], Timeout, token), "remove the app gateway");
    }

    public Task RemoveImageAsync(string image, CancellationToken token) => execute(["docker", "image", "rm", image], Timeout, token);

    public async Task RenameAsync(AppGatewayInstance instance, string name, CancellationToken token)
        => Require(await execute(["docker", "rename", instance.Id, name], Timeout, token), "rename the app gateway");

    private static string RunnerId()
        => Guid.TryParse(Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_ID"), out var id) ? id.ToString("D")
            : throw new InvalidOperationException("The app gateway waits until the Runner knows its identity.");

    private static List<string> RunArguments(string name, AppGatewaySetup setup, int port)
    {
        var arguments = new List<string>
        {
            "docker", "run", "--detach", "--name", name, "--restart", "unless-stopped",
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
        if (AppNetworkService.SelfContainer is not { } self) return null;
        var result = await execute(["docker", "container", "inspect", "--format",
            "{{.Image}} {{.HostConfig.NetworkMode}} {{with index .NetworkSettings.Networks .HostConfig.NetworkMode}}{{.IPAddress}}{{end}}", self], Timeout, token);
        Require(result, "inspect the Runner's container");
        var parts = result.Output.Trim().Split(' ');
        if (parts.Length != 3 || parts[1] is "default" or "bridge" or "host" or "none" || !System.Net.IPAddress.TryParse(parts[2], out _)) return null;
        var mount = $"type=volume,source=automaton-machine-runner-{InstallationId}-workspace,target=/routes,volume-subpath=workspace/runner/gateway,volume-nocopy,readonly";
        return new AppGatewaySetup(parts[0], parts[1], ["--mount", mount], new GatewayFallback(parts[2], RunnerPlatformPorts.GetRuntimeGatewayPort()));
    }

    public Task<AppGatewaySetup?> SetupAsync(CancellationToken token) => (readSetup ?? ReadSetupAsync)(token);

    private static void Require(InfrastructureCommandResponse result, string action)
    {
        if (!result.Success) throw new InvalidOperationException($"Docker could not {action}: {result.Error.Trim()}");
    }
}
