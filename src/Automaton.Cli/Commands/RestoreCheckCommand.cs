using System.CommandLine;
using System.Text.Json;
using Automaton.Cli.Services;

namespace Automaton.Cli.Commands;

internal static class RestoreCheckCommand
{
    internal static readonly string[] Schedules = ["daily", "weekly", "monthly"];

    internal static Command Build(ConfigService config)
    {
        var json = new Option<bool>("--json", "Print the result as JSON");
        var command = new Command("restore-check", "Show or change the check that restores the latest backup into a throwaway database (system administrators)") { json };
        command.SetHandler(context => ServerCommand.RunAsync(context, config, (client, asJson, ct) => ShowAsync(client, asJson, Console.Out, ct), json));

        var on = new Option<bool>("--on", "Turn the restore check on");
        var off = new Option<bool>("--off", "Turn the restore check off");
        var schedule = new Option<string?>("--schedule", "How often it runs: daily, weekly or monthly (default: keep the current one)");
        var setJson = new Option<bool>("--json", "Print the result as JSON");
        var set = new Command("set", "Turn the restore check on or off and change its schedule") { on, off, schedule, setJson };
        set.SetHandler(context => ServerCommand.RunAsync(context, config, (client, asJson, ct) => SetAsync(client,
            context.ParseResult.GetValueForOption(on), context.ParseResult.GetValueForOption(off),
            context.ParseResult.GetValueForOption(schedule), asJson, Console.Out, ct), setJson));

        var runJson = new Option<bool>("--json", "Print the result as JSON");
        var run = new Command("run", "Ask the server to run the restore check now") { runJson };
        run.SetHandler(context => ServerCommand.RunAsync(context, config, (client, asJson, ct) => RunAsync(client, asJson, Console.Out, ct), runJson));

        command.AddCommand(set);
        command.AddCommand(run);
        return command;
    }

    internal static async Task<bool> ShowAsync(AutomatonApiClient client, bool asJson, TextWriter output, CancellationToken ct)
    {
        var status = await client.GetRestoreCheckAsync(ct);
        if (asJson)
        {
            output.WriteLine(status.GetRawText());
            return true;
        }
        var enabled = status.TryGetProperty("enabled", out var flag) && flag.ValueKind == JsonValueKind.True;
        output.WriteLine($"Restore check: {(enabled ? "on" : "off")}, {Text(status, "schedule") ?? "weekly"}");
        output.WriteLine($"Next run: {Text(status, "nextRunAt") ?? "unknown"}");
        if (status.TryGetProperty("latest", out var latest) && latest.ValueKind == JsonValueKind.Object)
        {
            output.WriteLine($"Last result: {Text(latest, "state") ?? "unknown"} at {Text(latest, "checkedAt") ?? "unknown"}");
            if (Text(latest, "message") is { Length: > 0 } message) output.WriteLine(message);
        }
        else output.WriteLine("Last result: none yet");
        if (status.TryGetProperty("requestPending", out var pending) && pending.ValueKind == JsonValueKind.True)
            output.WriteLine("A restore check has been requested and is waiting for the server.");
        return true;
    }

    internal static async Task<bool> SetAsync(AutomatonApiClient client, bool on, bool off, string? schedule, bool asJson, TextWriter output, CancellationToken ct)
    {
        Validate(on, off, schedule);
        var current = on != off && schedule is not null ? default : await client.GetRestoreCheckAsync(ct);
        var enabled = on || (!off && current.TryGetProperty("enabled", out var flag) && flag.ValueKind == JsonValueKind.True);
        var chosen = schedule ?? Text(current, "schedule") ?? "weekly";
        await client.SetRestoreCheckAsync(enabled, chosen, ct);
        var message = $"Restore check set {(enabled ? "on" : "off")}, {chosen}. The server applies it within a minute.";
        if (asJson) output.WriteLine(JsonSerializer.Serialize(new { success = true, enabled, schedule = chosen, message }));
        else output.WriteLine(message);
        return true;
    }

    private static void Validate(bool on, bool off, string? schedule)
    {
        if (on == off && string.IsNullOrWhiteSpace(schedule)) throw new InvalidOperationException("Use --on or --off, and optionally --schedule daily, weekly or monthly.");
        if (on && off) throw new InvalidOperationException("Use either --on or --off, not both.");
        if (schedule is not null && !Schedules.Contains(schedule))
            throw new InvalidOperationException($"Choose a schedule: {string.Join(", ", Schedules)}.");
    }

    internal static async Task<bool> RunAsync(AutomatonApiClient client, bool asJson, TextWriter output, CancellationToken ct)
    {
        await client.StartRestoreCheckAsync(ct);
        const string message = "Restore check requested. See the result with: automaton server restore-check";
        output.WriteLine(asJson ? JsonSerializer.Serialize(new { success = true, message }) : message);
        return true;
    }

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;
}
