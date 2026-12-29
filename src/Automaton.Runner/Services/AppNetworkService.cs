using System.Net;
using System.Text.Json;
using Automaton.Core.Models;

namespace Automaton.Runner.Console.Services;

internal sealed record AppNetworkSubnet(uint Start, int PrefixLength)
{
    public uint End => Start + (uint)((1L << (32 - PrefixLength)) - 1);
    public bool Overlaps(AppNetworkSubnet other) => Start <= other.End && other.Start <= End;
    public override string ToString() => $"{new IPAddress(ToBytes(Start))}/{PrefixLength}";

    public static AppNetworkSubnet? TryParse(string text)
    {
        var parts = text.Split('/');
        if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork
            || !int.TryParse(parts[1], out var prefix) || prefix is < 0 or > 32) return null;
        var bytes = address.GetAddressBytes();
        var value = (uint)(bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3]);
        var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
        return new AppNetworkSubnet(value & mask, prefix);
    }

    private static byte[] ToBytes(uint value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
}

/// <summary>Creates, joins and removes the small Docker network of one app deployment target (#2694).</summary>
internal sealed class AppNetworkService(
    Func<IReadOnlyList<string>, TimeSpan, CancellationToken, Task<InfrastructureCommandResponse>> executor,
    Func<CancellationToken, Task<IReadOnlyList<AppNetworkSubnet>>>? hostRoutes = null,
    string? runnerContainer = null)
{
    public const string SettingName = "AUTOMATON_APP_NETWORKS";
    private const int PrefixLength = 28;
    private static readonly AppNetworkSubnet Pool = new(0x0AC80000, 16);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private const int RemoveAttempts = 5;
    private static readonly TimeSpan RemoveRetryDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>An administrator creates this file to turn app networks off; it stays when the Runner is upgraded.</summary>
    internal static string OffFile { get; set; } = "/app/config/app-networks-off";

    public static bool Enabled => !string.Equals(Environment.GetEnvironmentVariable(SettingName), "false", StringComparison.OrdinalIgnoreCase) && !File.Exists(OffFile);

    private const string RunnerLabel = "com.automaton.machine-runner-id";

    // Must sort after automaton-self-hosted-*: Docker sends the Runner's traffic through the first network by name.
    public static string NetworkName(Guid appId, Guid targetId) => "automaton-workload-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes($"{appId:N}-{targetId:N}")))[..24].ToLowerInvariant();

    public static IReadOnlyDictionary<string, string> Labels(Guid appId, Guid targetId) => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["com.automaton.managed"] = "true",
        ["com.automaton.runtime-kind"] = "app-network",
        ["com.automaton.app-id"] = appId.ToString(),
        ["com.automaton.deployment-target-id"] = targetId.ToString()
    };

    public static bool Active => Enabled && RunsInContainer && RunnerGatewayAccess.Secret is not null;

    internal static Func<bool> InContainer { get; set; } = () => File.Exists("/.dockerenv");

    public static bool RunsInContainer => InContainer();

    public static string? SelfContainer => RunsInContainer ? Environment.MachineName : null;

    public static IReadOnlyList<AppNetworkSubnet> ParseRoutes(string table)
        => table.Split('\n').Skip(1).Select(line => line.Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries))
            .Where(f => f.Length > 7 && uint.TryParse(f[1], System.Globalization.NumberStyles.HexNumber, null, out _)
                && uint.TryParse(f[7], System.Globalization.NumberStyles.HexNumber, null, out _))
            .Select(f => ToSubnet(f[1], f[7])).OfType<AppNetworkSubnet>().ToList();

    /// <summary>Inside the Runner's container /proc/net/route shows the container's routes; the machine's are read by a helper on the host network.</summary>
    private async Task<IReadOnlyList<AppNetworkSubnet>> ReadMachineRoutesAsync(CancellationToken token)
    {
        if (hostRoutes is not null) return await hostRoutes(token);
        try
        {
            if (runnerContainer is null) return ParseRoutes(await File.ReadAllTextAsync("/proc/net/route", token));
            var image = await executor(["docker", "container", "inspect", "--format", "{{.Image}}", runnerContainer], Timeout, token);
            Require(image, "read the Runner's image");
            var routes = await executor(["docker", "run", "--rm", "--network", "host", "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--read-only", "--pull", "never", "--entrypoint", "cat", image.Output.Trim(), "/proc/net/route"], Timeout, token);
            Require(routes, "read the machine's routes");
            return ParseRoutes(routes.Output);
        }
        catch (IOException) { return []; }
    }

    private static AppNetworkSubnet? ToSubnet(string destination, string mask)
    {
        var d = uint.Parse(destination, System.Globalization.NumberStyles.HexNumber);
        var m = uint.Parse(mask, System.Globalization.NumberStyles.HexNumber);
        var prefix = System.Numerics.BitOperations.PopCount(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(m));
        var host = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(d);
        return prefix == 0 ? null : new AppNetworkSubnet(host, prefix);
    }

    /// <summary>Returns the app's network name, creating it on a free /28 when it does not exist.</summary>
    public Task<string> CreateOrFindAsync(Guid appId, Guid targetId, CancellationToken token)
        => CreateOrFindNamedAsync(NetworkName(appId, targetId), Labels(appId, targetId), token);

    /// <summary>Creates a network of this name on a free /28, or checks that an existing one carries every given label.</summary>
    public async Task<string> CreateOrFindNamedAsync(string name, IReadOnlyDictionary<string, string> labels, CancellationToken token)
    {
        await Gate.WaitAsync(token);
        try
        {
            if (await InspectLabelsAsync(name, token) is { } existing)
            {
                RequireLabels(name, existing, labels);
                return name;
            }
            var subnet = await PickSubnetAsync(token);
            var arguments = new List<string> { "docker", "network", "create", "--driver", "bridge", "--subnet", subnet.ToString() };
            foreach (var label in labels) { arguments.Add("--label"); arguments.Add($"{label.Key}={label.Value}"); }
            if (!labels.ContainsKey(RunnerLabel) && Guid.TryParse(Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_ID"), out var runnerId))
                arguments.AddRange(["--label", $"{RunnerLabel}={runnerId:D}"]);
            arguments.Add(name);
            Require(await executor(arguments, Timeout, token), "create the app network");
            return name;
        }
        finally { Gate.Release(); }
    }

    /// <summary>The app's network name when it exists and is this app's, otherwise null.</summary>
    public async Task<string?> FindAsync(Guid appId, Guid targetId, CancellationToken token)
    {
        var name = NetworkName(appId, targetId);
        if (await InspectLabelsAsync(name, token) is not { } labels) return null;
        RequireOwned(name, labels, appId, targetId);
        return name;
    }

    public Task JoinRunnerToAsync(string network, CancellationToken token)
        => runnerContainer is null ? Task.CompletedTask : JoinNamedAsync(network, runnerContainer, token);

    public async Task JoinNamedAsync(string network, string container, CancellationToken token)
    {
        RequireContainerName(container);
        var result = await executor(["docker", "network", "connect", network, container], Timeout, token);
        if (!result.Success && !result.Error.Contains("already exists", StringComparison.OrdinalIgnoreCase)) Require(result, "join the app network");
    }

    public Task JoinRunnerAsync(Guid appId, Guid targetId, CancellationToken token)
        => runnerContainer is null ? Task.CompletedTask : JoinAsync(appId, targetId, runnerContainer, token);

    public async Task JoinAsync(Guid appId, Guid targetId, string container, CancellationToken token)
    {
        RequireContainerName(container);
        var name = await RequireOwnedAsync(appId, targetId, token);
        var result = await executor(["docker", "network", "connect", name, container], Timeout, token);
        if (!result.Success && !result.Error.Contains("already exists", StringComparison.OrdinalIgnoreCase)) Require(result, "join the app network");
    }

    public async Task LeaveAsync(Guid appId, Guid targetId, string container, CancellationToken token)
    {
        RequireContainerName(container);
        var name = await RequireOwnedAsync(appId, targetId, token);
        var result = await executor(["docker", "network", "disconnect", "--force", name, container], Timeout, token);
        if (!result.Success && !result.Error.Contains("is not connected", StringComparison.OrdinalIgnoreCase)
            && !result.Error.Contains("not found", StringComparison.OrdinalIgnoreCase)
            && !result.Error.Contains("No such container", StringComparison.OrdinalIgnoreCase)) Require(result, "leave the app network");
    }

    public async Task RemoveAsync(Guid appId, Guid targetId, CancellationToken token)
    {
        var name = NetworkName(appId, targetId);
        if (await InspectLabelsAsync(name, token) is not { } labels) return;
        RequireOwned(name, labels, appId, targetId);
        for (var attempt = 1; ; attempt++)
        {
            if (runnerContainer is not null) await LeaveAsync(appId, targetId, runnerContainer, token);
            if (runnerContainer is not null)
                foreach (var gateway in AppGatewayContainer.AllNames) await LeaveAsync(appId, targetId, gateway, token);
            var removed = await executor(["docker", "network", "rm", name], Timeout, token);
            if (attempt == RemoveAttempts || removed.Success || !removed.Error.Contains("active endpoints", StringComparison.OrdinalIgnoreCase))
            {
                Require(removed, "remove the app network");
                return;
            }
            await Task.Delay(RemoveRetryDelay, token);
        }
    }

    private async Task<string> RequireOwnedAsync(Guid appId, Guid targetId, CancellationToken token)
    {
        var name = NetworkName(appId, targetId);
        var labels = await InspectLabelsAsync(name, token) ?? throw new InvalidOperationException("The app network does not exist.");
        RequireOwned(name, labels, appId, targetId);
        return name;
    }

    private static void RequireOwned(string name, IReadOnlyDictionary<string, string> actual, Guid appId, Guid targetId)
        => RequireLabels(name, actual, Labels(appId, targetId));

    private static void RequireLabels(string name, IReadOnlyDictionary<string, string> actual, IReadOnlyDictionary<string, string> expected)
    {
        foreach (var label in expected)
            if (!actual.TryGetValue(label.Key, out var value) || value != label.Value)
                throw new InvalidOperationException($"Docker network {name} exists but is not this app's Automaton network; refusing to use it.");
    }

    private async Task<Dictionary<string, string>?> InspectLabelsAsync(string name, CancellationToken token)
    {
        var result = await executor(["docker", "network", "inspect", "--format", "{{json .Labels}}", name], Timeout, token);
        if (!result.Success)
        {
            if (result.Error.Contains("No such network", StringComparison.OrdinalIgnoreCase)
                || result.Error.Contains("not found", StringComparison.OrdinalIgnoreCase)) return null;
            Require(result, "inspect the app network");
        }
        return JsonSerializer.Deserialize<Dictionary<string, string>>(result.Output.Trim()) ?? [];
    }

    private async Task<AppNetworkSubnet> PickSubnetAsync(CancellationToken token)
    {
        var used = (await ReadMachineRoutesAsync(token)).ToList();
        var listed = await executor(["docker", "network", "ls", "--quiet", "--no-trunc"], Timeout, token);
        Require(listed, "list Docker networks");
        var ids = listed.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (ids.Length > 0)
        {
            var inspected = await executor(["docker", "network", "inspect", "--format", "{{range .IPAM.Config}}{{.Subnet}} {{end}}", .. ids], Timeout, token);
            Require(inspected, "read Docker network subnets");
            used.AddRange(inspected.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(AppNetworkSubnet.TryParse).OfType<AppNetworkSubnet>());
        }
        var size = 1u << (32 - PrefixLength);
        for (var start = Pool.Start; start <= Pool.End - (size - 1); start += size)
        {
            var candidate = new AppNetworkSubnet(start, PrefixLength);
            if (!used.Any(candidate.Overlaps)) return candidate;
        }
        throw new InvalidOperationException("No free subnet is left for an app network; remove unused app networks or free the 10.200.0.0/16 range.");
    }

    private static void RequireContainerName(string container)
    {
        if (string.IsNullOrWhiteSpace(container) || container.StartsWith('-'))
            throw new ArgumentException("A container name must not be empty or start with '-'.", nameof(container));
    }

    private static void Require(InfrastructureCommandResponse result, string action)
    {
        if (!result.Success) throw new InvalidOperationException($"Docker could not {action}: {result.Error.Trim()}");
    }
}
