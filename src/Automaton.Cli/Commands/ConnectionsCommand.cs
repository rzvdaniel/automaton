using System.CommandLine;
using System.Text.Json;
using Automaton.Cli.Services;

namespace Automaton.Cli.Commands;

internal static class ConnectionsCommand
{
    private const string AppHelp = "App id, or the exact name of an app with a waiting connection (the app that asks)";

    public static Command Build(ConfigService config)
        => new("connections", "Show and decide which apps may use which other apps")
        {
            BuildList(config), BuildChoose(config),
            BuildDecision(config, "approve", "Let the app use the other one (system administrator)\nExample: automaton connections approve log-stats LOGS",
                (client, appId, name, view) => client.DecideConnectionAsync(appId, name, true, CatalogInstallCommand.Text(view, "fingerprint"))),
            BuildDecision(config, "reject", "Refuse what waits; what was approved before stays (system administrator)",
                (client, appId, name, view) => client.DecideConnectionAsync(appId, name, false, CatalogInstallCommand.Text(view, "fingerprint"))),
            BuildDecision(config, "remove", "Remove the connection; it stops at once (system administrator)",
                (client, appId, name, _) => client.RemoveConnectionAsync(appId, name))
        };

    private static Command BuildList(ConfigService config)
    {
        var pending = new Option<bool>("--pending", "Everything on this server that waits for a decision (system administrator)");
        var app = new Option<string?>("--app", "App id; default is the app of this folder");
        var json = new Option<bool>("--json", "Print the result as JSON");
        var command = new Command("list", "List an app's connections, or with --pending what waits\nExample: automaton connections list --pending") { pending, app, json };
        command.SetHandler((bool waiting, string? appId, bool asJson) => CatalogInstallCommand.RunAsync(asJson, async () =>
        {
            using var client = CatalogInstallCommand.Connect(config);
            var result = waiting ? await client.GetWaitingConnectionsAsync() : await client.GetConnectionsAsync(appId ?? LinkedApp(config));
            if (asJson) { CliJson.Write(new { success = true, connections = result }); return; }
            var views = (waiting ? new[] { "items" } : ["canUse", "usedBy"]).SelectMany(part => result.GetProperty(part).EnumerateArray()).ToList();
            Console.WriteLine(views.Count == 0 ? waiting ? "No connections are waiting." : "No connections."
                : string.Join(Environment.NewLine + Environment.NewLine, views.Select(Describe)));
        }), pending, app, json);
        return command;
    }

    private static Command BuildChoose(ConfigService config)
    {
        var app = new Argument<string>("app", AppHelp);
        var name = new Argument<string>("connection", "The name of the connection, such as LOGS");
        var other = new Argument<string>("other-app", "Id of the app it may ask to use; `connections list` shows the choices");
        var json = new Option<bool>("--json", "Print the result as JSON");
        var command = new Command("choose", "Choose the exact app a connection is for (system administrator)") { app, name, other, json };
        command.SetHandler((string reference, string connection, string otherId, bool asJson) => CatalogInstallCommand.RunAsync(asJson, async () =>
        {
            using var client = CatalogInstallCommand.Connect(config);
            await client.ChooseConnectionAppAsync(await ResolveAppAsync(client, reference), connection, otherId);
            if (asJson) CliJson.Write(new { success = true });
            else Console.WriteLine($"Chosen. {connection} now waits for approval.");
        }), app, name, other, json);
        return command;
    }

    private static Command BuildDecision(ConfigService config, string verb, string description, Func<AutomatonApiClient, string, string, JsonElement, Task> send)
    {
        var app = new Argument<string>("app", AppHelp);
        var name = new Argument<string>("connection", "The name of the connection, such as LOGS");
        var json = new Option<bool>("--json", "Print the result as JSON");
        var command = new Command(verb, description) { app, name, json };
        command.SetHandler((string reference, string connection, bool asJson) => CatalogInstallCommand.RunAsync(asJson, async () =>
        {
            using var client = CatalogInstallCommand.Connect(config);
            var appId = await ResolveAppAsync(client, reference);
            var view = (await client.GetConnectionsAsync(appId)).GetProperty("canUse").EnumerateArray()
                .FirstOrDefault(item => CatalogInstallCommand.Text(item, "name") == connection);
            if (view.ValueKind != JsonValueKind.Object) throw new InvalidOperationException($"The app has no connection named {connection}.");
            if (!asJson) Console.WriteLine(Describe(view) + Environment.NewLine);
            await send(client, appId, connection, view);
            if (asJson) CliJson.Write(new { success = true, appId, connection, before = view });
            else Console.WriteLine($"Done: {verb} {connection}.");
        }), app, name, json);
        return command;
    }

    internal static string Describe(JsonElement view)
    {
        string Text(string property) => CatalogInstallCommand.Text(view, property);
        var (app, provider) = (view.GetProperty("app"), view.GetProperty("provider"));
        var lines = new List<string>
        {
            $"{Text("name")}: {Party(app)} -> {(provider.ValueKind == JsonValueKind.Object ? Party(provider) : $"choose an app ({Text("wantedApp")})")}",
            $"  {Text("status")}{(view.GetProperty("needsAdministrator").GetBoolean() ? ", needs a system administrator" : "")}"
        };
        void Add(string label, string value) { if (value.Length > 0) lines.Add($"  {label}: {value}"); }
        Add("offer", Text("offer"));
        Add("the other app says it can", Text("summary"));
        Add("the other app says it cannot", Text("cannot"));
        Add("allowed now", string.Join(", ", CatalogInstallCommand.Strings(view, "allowed")));
        Add("waiting", string.Join(", ", CatalogInstallCommand.Strings(view, "waiting")));
        Add("the asking app also uses", string.Join(", ", CatalogInstallCommand.Strings(view, "alsoUses")));
        foreach (var choice in view.GetProperty("choices").EnumerateArray())
            Add("choice", $"{CatalogInstallCommand.Text(choice, "id")}  {CatalogInstallCommand.Text(choice, "name")}");
        return string.Join(Environment.NewLine, lines);
    }

    private static string Party(JsonElement app)
    {
        string Text(string property) => CatalogInstallCommand.Text(app, property);
        var source = Text("source");
        return $"{Text("name")} [{Text("id")}, of {Text("owner")}, open to: {Text("audience")}{(source.Length > 0 ? $", from {source}" : "")}]";
    }

    private static string LinkedApp(ConfigService config)
    {
        var directory = Directory.GetCurrentDirectory();
        var appId = config.TryLoadProjectConfig(directory) is { } project ? config.ResolveContext(project, directory, null).AppId : null;
        return string.IsNullOrWhiteSpace(appId) ? throw new InvalidOperationException("This folder has no linked app. Add --app <id> or --pending.") : appId;
    }

    private static async Task<string> ResolveAppAsync(AutomatonApiClient client, string reference)
    {
        if (Guid.TryParse(reference, out _)) return reference;
        var ids = (await client.GetWaitingConnectionsAsync()).GetProperty("items").EnumerateArray().Select(item => item.GetProperty("app"))
            .Where(app => string.Equals(CatalogInstallCommand.Text(app, "name"), reference, StringComparison.OrdinalIgnoreCase))
            .Select(app => CatalogInstallCommand.Text(app, "id")).Distinct().ToList();
        return ids.Count == 1 ? ids[0]
            : throw new InvalidOperationException(ids.Count == 0 ? $"No app named '{reference}' has a waiting connection. Use its app id." : $"More than one waiting app is named '{reference}'; use its app id.");
    }
}
