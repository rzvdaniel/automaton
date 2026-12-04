using System.Text.Json;
using Automaton.Core.Models;

namespace Automaton.Runner.Console.Services;

/// <summary>
/// Finds app containers Docker keeps restarting, for the Machine Management host report, so a brokered Runner never has to
/// queue a probe operation. Containers are named <c>automaton-app-&lt;app&gt;-&lt;target&gt;-&lt;candidate&gt;</c> (ids without hyphens).
/// </summary>
internal sealed class CrashLoopReader
{
    private const int MaximumContainers = 200;
    private readonly Dictionary<string, int> lastRestartCounts = [];

    /// <summary>Null when Docker cannot be read, so the server keeps what it knows.</summary>
    public async Task<IReadOnlyList<CrashLoopingApp>?> ReadAsync(CancellationToken token)
    {
        var list = await HostHealthCollector.DockerGetAsync(
            "/containers/json?all=true&filters=" + Uri.EscapeDataString("{\"name\":[\"automaton-app-\"]}"), token);
        if (list is null) return null;
        var states = new List<(CrashLoopingApp App, string Id, bool Restarting, int RestartCount)>();
        foreach (var (app, id) in ParseContainers(list).Take(MaximumContainers))
        {
            var inspected = ParseInspect(await HostHealthCollector.DockerGetAsync($"/containers/{Uri.EscapeDataString(id)}/json", token));
            if (inspected is { } state) states.Add((app, id, state.Restarting, state.RestartCount));
        }
        return Evaluate(states);
    }

    internal IReadOnlyList<CrashLoopingApp> Evaluate(IEnumerable<(CrashLoopingApp App, string Id, bool Restarting, int RestartCount)> states)
    {
        var found = new HashSet<CrashLoopingApp>();
        var seen = new Dictionary<string, int>();
        foreach (var (app, id, restarting, count) in states)
        {
            seen[id] = count;
            if (restarting || lastRestartCounts.TryGetValue(id, out var last) && count > last) found.Add(app);
        }
        lastRestartCounts.Clear();
        foreach (var (id, count) in seen) lastRestartCounts[id] = count;
        return found.ToList();
    }

    internal static IReadOnlyList<(CrashLoopingApp App, string ContainerId)> ParseContainers(string? json)
    {
        var found = new List<(CrashLoopingApp, string)>();
        try
        {
            using var document = JsonDocument.Parse(json ?? "");
            if (document.RootElement.ValueKind != JsonValueKind.Array) return found;
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("Id", out var id) || id.GetString() is not { Length: > 0 } containerId
                    || !item.TryGetProperty("Names", out var names) || names.ValueKind != JsonValueKind.Array) continue;
                foreach (var name in names.EnumerateArray())
                    if (ParseName(name.GetString()) is { } app) { found.Add((app, containerId)); break; }
            }
        }
        catch (JsonException) { }
        return found;
    }

    internal static CrashLoopingApp? ParseName(string? name)
    {
        var parts = name?.TrimStart('/').Split('-');
        return parts is ["automaton", "app", var app, var target, _]
            && Guid.TryParseExact(app, "N", out var appId) && Guid.TryParseExact(target, "N", out var targetId)
            ? new CrashLoopingApp(appId, targetId) : null;
    }

    internal static (bool Restarting, int RestartCount)? ParseInspect(string? json)
    {
        try
        {
            using var document = JsonDocument.Parse(json ?? "");
            var root = document.RootElement;
            var restarting = root.TryGetProperty("State", out var state) && state.TryGetProperty("Restarting", out var flag) && flag.ValueKind == JsonValueKind.True;
            var count = root.TryGetProperty("RestartCount", out var number) && number.TryGetInt32(out var value) ? value : 0;
            return (restarting, count);
        }
        catch (JsonException) { return null; }
    }
}
