using System.Globalization;
using System.Net;
using System.Text.Json;
using Automaton.Core.Models;

namespace Automaton.Runner.Console.Services;

internal sealed class MachineStaticServingContainer(
    Func<IReadOnlyList<string>, TimeSpan, CancellationToken, Task<InfrastructureCommandResponse>> execute,
    MachineStaticServingOptions options,
    Func<MachineStaticServerEndpoint, Task<bool>>? answers = null)
{
    private static readonly Serilog.ILogger Logger = Serilog.Log.ForContext<MachineStaticServingContainer>();
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private bool leftoverChecked;
    private static readonly TimeSpan DockerTimeout = TimeSpan.FromMinutes(5);
    /// <summary>"nginx -s reload" returns while the old workers still answer with the old configuration.</summary>
    internal static readonly TimeSpan OldWorkersStopWithin = TimeSpan.FromSeconds(1);
    private readonly AppNetworkService appNetworks = new(execute, runnerContainer: AppNetworkService.SelfContainer);

    public MachineStaticServingContainer(
        InfrastructureCommandService infrastructureCommandService,
        MachineStaticServingOptions options)
        : this((arguments, timeout, cancellationToken) =>
            infrastructureCommandService.ExecuteTypedDockerAsync(arguments, timeout, cancellationToken), options)
    {
    }

    public async Task<MachineStaticServerEndpoint?> EnsureAsync(
        HostContainerScope scope,
        CancellationToken cancellationToken)
    {
        if (!IsAuthorized(scope) || !options.IsValid()) return null;
        if (!await HostContainerResourcePolicy.EnsureVolumeAsync(scope, execute, cancellationToken)) return null;
        var runtimeHostAddress = HostContainerRuntimeEndpoint.GetPrivateRuntimeHostAddress();
        var network = AppNetworkService.Active ? await appNetworks.CreateOrFindNamedAsync(NetworkName(), NetworkLabels(scope), cancellationToken) : null;
        if (network is not null) await appNetworks.JoinRunnerToAsync(network, cancellationToken);

        if (network is not null) await RecoverInterruptedMoveAsync(cancellationToken);
        var inspection = await InspectAsync(scope, cancellationToken);
        if (network is null) await JoinExistingNetworkAsync(inspection?.Endpoint, cancellationToken);
        return inspection is { Running: true } ? inspection.Endpoint : await StartAsync(scope, runtimeHostAddress, network, inspection is not null, cancellationToken);
    }

    private async Task<MachineStaticServerEndpoint?> StartAsync(
        HostContainerScope scope, string runtimeHostAddress, string? network, bool exists, CancellationToken cancellationToken)
    {
        if (!exists)
        {
            var pull = await execute(["docker", "pull", options.Image], DockerTimeout, cancellationToken);
            if (!pull.Success) return null;
            var run = await execute(BuildRunArguments(scope, runtimeHostAddress, network), DockerTimeout, cancellationToken);
            if (!run.Success) return null;
        }
        else
        {
            var start = await execute(["docker", "start", ContainerName()], DockerTimeout, cancellationToken);
            if (!start.Success) return null;
        }
        var inspection = await InspectAsync(scope, runtimeHostAddress, cancellationToken);
        if (network is null) await JoinExistingNetworkAsync(inspection?.Endpoint, cancellationToken);
        if (inspection?.Endpoint is { } endpoint && !await (answers ?? AnswersAsync)(endpoint))
            Logger.Warning("The static-site container started but does not answer yet");
        return inspection?.Endpoint;
    }

    public async Task MoveExistingAsync(HostContainerScope scope, SemaphoreSlim requests, CancellationToken cancellationToken)
    {
        if (!IsAuthorized(scope)) return;
        await requests.WaitAsync(cancellationToken);
        try { await RecoverInterruptedMoveAsync(cancellationToken); }
        finally { requests.Release(); }
        if (await InspectAsync(scope, cancellationToken) is not { OnNetwork: false }) return;
        var pull = await execute(["docker", "pull", options.Image], DockerTimeout, cancellationToken);
        if (!pull.Success)
        {
            Logger.Warning("The static-site container stays on the shared network, because its image could not be downloaded: {Error}", pull.Error);
            return;
        }
        await requests.WaitAsync(cancellationToken);
        try
        {
            var network = await appNetworks.CreateOrFindNamedAsync(NetworkName(), NetworkLabels(scope), cancellationToken);
            await EnsureAsync(scope, cancellationToken);
            if (await InspectAsync(scope, cancellationToken) is { OnNetwork: false }) await MoveAsync(scope, network);
        }
        finally { requests.Release(); }
    }

    private async Task MoveAsync(HostContainerScope scope, string network)
    {
        var runtimeHostAddress = HostContainerRuntimeEndpoint.GetPrivateRuntimeHostAddress();
        var renamed = await execute(["docker", "rename", ContainerName(), PreviousName()], DockerTimeout, CancellationToken.None);
        if (!renamed.Success)
        {
            Logger.Warning("The static-site container stays on the shared network, because it could not be renamed: {Error}", renamed.Error);
            return;
        }
        try
        {
            var run = await execute(BuildRunArguments(scope, runtimeHostAddress, network), DockerTimeout, CancellationToken.None);
            var moved = run.Success ? await InspectAsync(scope, runtimeHostAddress, CancellationToken.None) : null;
            if (moved?.Endpoint is { } endpoint && await (answers ?? AnswersAsync)(endpoint))
            {
                var removed = await execute(["docker", "rm", "--force", PreviousName()], DockerTimeout, CancellationToken.None);
                if (!removed.Success) Logger.Warning("The previous static-site container {Name} could not be removed and still publishes its port: {Error}", PreviousName(), removed.Error);
                return;
            }
            Logger.Warning("The static-site container does not answer on its own network, so the previous one stays: {Error}", run.Error);
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Could not move the static-site container to its own network; the previous one stays");
        }
        await RestorePreviousAsync();
    }

    private async Task RestorePreviousAsync()
    {
        await execute(["docker", "rm", "--force", ContainerName()], DockerTimeout, CancellationToken.None);
        var restored = await execute(["docker", "rename", PreviousName(), ContainerName()], DockerTimeout, CancellationToken.None);
        if (!restored.Success) throw new InvalidOperationException($"The previous static-serving container could not be restored: {restored.Error}");
    }

    /// <summary>A Runner that stopped halfway through a move leaves the old container under its other name: the move starts over.</summary>
    private async Task RecoverInterruptedMoveAsync(CancellationToken cancellationToken)
    {
        if (leftoverChecked) return;
        var leftover = await execute(["docker", "container", "inspect", "--format", "{{.Id}}", PreviousName()], DockerTimeout, cancellationToken);
        if (leftover.Success) await RestorePreviousAsync();
        else if (!IsMissingContainer(leftover.Error)) return;
        leftoverChecked = true;
    }

    private static async Task<bool> AnswersAsync(MachineStaticServerEndpoint endpoint)
    {
        var until = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < until)
        {
            try
            {
                using var response = await Http.GetAsync(new Uri(endpoint.BaseAddress, "healthz"));
                return response.IsSuccessStatusCode;
            }
            catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException) { await Task.Delay(500); }
        }
        return false;
    }

    private Task JoinExistingNetworkAsync(MachineStaticServerEndpoint? endpoint, CancellationToken cancellationToken)
        => endpoint is null || IPAddress.TryParse(endpoint.Address, out _) ? Task.CompletedTask : appNetworks.JoinRunnerToAsync(NetworkName(), cancellationToken);

    public async Task<bool> ReloadAsync(HostContainerScope scope, CancellationToken cancellationToken)
    {
        if (!IsAuthorized(scope)) return false;
        var inspection = await InspectAsync(scope, cancellationToken);
        if (inspection is null || !inspection.Running) return true;

        var test = await execute(["docker", "exec", ContainerName(), "nginx", "-t"], DockerTimeout, cancellationToken);
        if (!test.Success) return false;
        var reload = await execute(["docker", "exec", ContainerName(), "nginx", "-s", "reload"], DockerTimeout, cancellationToken);
        if (reload.Success) await Task.Delay(OldWorkersStopWithin, cancellationToken);
        return reload.Success;
    }

    private async Task<ContainerInspection?> InspectAsync(
        HostContainerScope scope,
        CancellationToken cancellationToken)
        => await InspectAsync(scope, HostContainerRuntimeEndpoint.GetPrivateRuntimeHostAddress(), cancellationToken);

    private async Task<ContainerInspection?> InspectAsync(
        HostContainerScope scope,
        string runtimeHostAddress,
        CancellationToken cancellationToken)
    {
        var result = await execute(
            ["docker", "container", "inspect", "--format", "{{json .}}", ContainerName()],
            DockerTimeout,
            cancellationToken);
        if (!result.Success)
        {
            if (IsMissingContainer(result.Error)) return null;
            throw new InvalidOperationException("The Machine Management Runner could not inspect its static-serving container.");
        }

        using var document = JsonDocument.Parse(result.Output);
        var root = document.RootElement;
        var labels = JsonSerializer.Deserialize<Dictionary<string, string>>(
            root.GetProperty("Config").GetProperty("Labels")) ?? [];
        var expected = ExpectedLabels(scope);
        if (expected.Any(pair => !labels.TryGetValue(pair.Key, out var value) || value != pair.Value))
            throw new UnauthorizedAccessException("The existing static-serving container is not owned by this Machine Management Runner.");

        var running = root.GetProperty("State").GetProperty("Running").GetBoolean();
        return new ContainerInspection(running, running ? ReadEndpoint(root, options.ContainerPort, runtimeHostAddress, labels) : null,
            labels.ContainsKey(HostContainerRuntimeEndpoint.PortLabel));
    }

    private IReadOnlyList<string> BuildRunArguments(HostContainerScope scope, string runtimeHostAddress, string? network)
    {
        var installationId = RequireInstallationId();
        var volume = HostContainerResourcePolicy.VolumeName(scope);
        var limits = new HostContainerResourceLimits(options.CpuLimitCores, options.MemoryLimitMb, options.PidsLimit);
        var arguments = new List<string>
        {
            "docker", "run", "--detach", "--name", ContainerName(), "--restart", "unless-stopped",
            "--label", "automaton.managed=true",
            "--label", $"automaton.machine-runner-id={scope.MachineRunnerId:D}",
            "--label", $"automaton.installation-id={installationId}",
            "--label", "automaton.resource=machine-static-server",
            "--read-only",
            "--tmpfs", "/tmp:rw,nosuid,nodev,size=16m",
            "--tmpfs", "/var/cache/nginx:rw,nosuid,nodev,size=32m",
            "--tmpfs", "/var/run:rw,nosuid,nodev,size=1m",
            "--log-driver", "local",
            "--log-opt", $"max-size={options.DockerLogMaxSizeMb}m",
            "--log-opt", $"max-file={options.DockerLogMaxFiles}",
            "--cpus", limits.CpuLimitCores.ToString(CultureInfo.InvariantCulture),
            "--memory", $"{limits.MemoryLimitMb}m",
            "--pids-limit", limits.PidsLimit.ToString(CultureInfo.InvariantCulture),
            "--mount", VolumeMount(volume, "workspace/published-static/sites", "/sites"),
            "--mount", VolumeMount(volume, "workspace/published-static/metadata/nginx", "/etc/nginx/conf.d"),
        };
        arguments.AddRange(network is null
            ? ["--publish", $"{FormatDockerHostAddress(runtimeHostAddress)}::{options.ContainerPort}/tcp"]
            : HostContainerRuntimeEndpoint.NetworkArguments(network, ContainerName(), options.ContainerPort));
        arguments.Add(options.Image);
        return arguments;
    }

    private static string FormatDockerHostAddress(string address)
    {
        if (!IPAddress.TryParse(address, out var parsed))
            throw new InvalidOperationException("The configured private runtime host address is invalid.");
        return parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{parsed}]" : parsed.ToString();
    }

    private static bool IsAuthorized(HostContainerScope scope)
        => HostContainerRunnerAuthorization.Validate() is null
            && HostContainerRunnerAuthorization.ValidateScope(
                new HostContainerExecutionRequest { Scope = scope }) is null
            && scope.MachineRunnerId != Guid.Empty;

    private static Dictionary<string, string> ExpectedLabels(HostContainerScope scope)
        => new(StringComparer.Ordinal)
        {
            ["automaton.managed"] = "true",
            ["automaton.machine-runner-id"] = scope.MachineRunnerId.ToString("D"),
            ["automaton.installation-id"] = RequireInstallationId(),
            ["automaton.resource"] = "machine-static-server"
        };

    internal static string NetworkName() => $"automaton-static-net-{RequireInstallationId()[3..]}";

    internal static Dictionary<string, string> NetworkLabels(HostContainerScope scope)
        => new(StringComparer.Ordinal)
        {
            ["com.automaton.managed"] = "true",
            ["com.automaton.runtime-kind"] = "static-site-network",
            ["com.automaton.machine-runner-id"] = scope.MachineRunnerId.ToString("D")
        };

    private static string ContainerName() => $"automaton-static-{RequireInstallationId()[3..]}";

    private static string PreviousName() => $"{ContainerName()}-previous";

    private static string RequireInstallationId()
    {
        var value = Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_INSTALLATION_ID");
        if (value is not { Length: 35 } || !value.StartsWith("sh_", StringComparison.Ordinal)
            || !Guid.TryParseExact(value.AsSpan(3), "N", out _))
            throw new InvalidOperationException("The Machine Management Runner installation identity is unavailable.");
        return value;
    }

    private static string VolumeMount(string volume, string subpath, string target)
        => string.Join(',', new[]
        {
            "type=volume", $"source={volume}", $"target={target}", $"volume-subpath={subpath}", "volume-nocopy", "readonly"
        }.Select(value => "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""));

    private static MachineStaticServerEndpoint ReadEndpoint(JsonElement root, int containerPort, string runtimeHostAddress, Dictionary<string, string> labels)
    {
        if (labels.ContainsKey(HostContainerRuntimeEndpoint.PortLabel))
        {
            var own = HostContainerRuntimeEndpoint.ReadNetworkEndpoint(root, string.Empty, true, labels, false);
            return new MachineStaticServerEndpoint($"{own.HostAddress}.{NetworkName()}", own.HostPort!.Value);
        }
        var bindings = root.GetProperty("NetworkSettings").GetProperty("Ports")
            .GetProperty($"{containerPort}/tcp");
        if (bindings.ValueKind != JsonValueKind.Array || bindings.GetArrayLength() != 1)
            throw new InvalidDataException("Docker did not publish exactly one static-server endpoint.");
        var binding = bindings[0];
        var host = binding.GetProperty("HostIp").GetString();
        if (!IPAddress.TryParse(host, out var actualAddress)
            || !actualAddress.Equals(IPAddress.Parse(runtimeHostAddress))
            || !int.TryParse(binding.GetProperty("HostPort").GetString(), out var port)
            || port is < 1 or > 65_535)
            throw new InvalidDataException("Docker returned an invalid private static-server endpoint.");
        return new MachineStaticServerEndpoint(host, port);
    }

    private static bool IsMissingContainer(string error)
        => error.Contains("No such container", StringComparison.OrdinalIgnoreCase)
            || error.Contains("No such object", StringComparison.OrdinalIgnoreCase);

    private sealed record ContainerInspection(bool Running, MachineStaticServerEndpoint? Endpoint, bool OnNetwork);
}
