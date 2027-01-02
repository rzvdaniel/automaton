using Automaton.Core.Models;
using System.CommandLine;
using Automaton.Cli.Models;
using Automaton.Cli.Services;
using Spectre.Console;

namespace Automaton.Cli.Commands;

/// <summary>API keys of the signed-in user. The key is shown once; <c>--out</c> writes it to a private file instead.</summary>
public static class KeysCommand
{
    public static Command Build(ConfigService config)
    {
        var command = new Command("keys", "Create, list and delete your API keys, for example for an MCP client");
        var name = new Option<string>("--name", "Name of the key") { IsRequired = true };
        var scope = new Option<string>("--scope", () => "developer", "developer or runner");
        var output = new Option<string?>("--out", "Write the key to this file (owner-only) instead of printing it");
        var email = new Option<string>("--email", "Your email; the password is read from standard input (a saved key cannot create keys)") { IsRequired = true };
        var json = new Option<bool>("--json", "Print the result as JSON");
        var server = ServerOption();
        var create = new Command("create", "Create an API key; the key is shown once") { name, email, scope, output, server, json };
        create.SetHandler((string keyName, string mail, string keyScope, string? path, string? address, bool asJson) =>
            CreateAsync(config, keyName, mail, keyScope, path, address, asJson), name, email, scope, output, server, json);
        command.AddCommand(create);
        command.AddCommand(BuildList(config));
        command.AddCommand(BuildDelete(config));
        return command;
    }

    private static Option<string> EmailOption() =>
        new("--email", "Your email; the password is read from standard input (a saved key cannot manage keys)") { IsRequired = true };

    private static Option<string?> ServerOption() => new("--server", "API address, for example after automaton logout (default: the server you are signed in to)");

    private static Command BuildList(ConfigService config)
    {
        var email = EmailOption();
        var server = ServerOption();
        var json = new Option<bool>("--json", "Print the result as JSON");
        var list = new Command("list", "List your API keys with their IDs; never shows a key itself") { email, server, json };
        list.SetHandler((string mail, string? address, bool asJson) => RunAsync(asJson, async () =>
        {
            var (client, password) = Connect(config, address, "list");
            using (client)
            {
                var keys = await ListAsync(client, mail, password);
                if (asJson) CliJson.Write(new { success = true, keys });
                else Console.WriteLine(FormatList(keys));
            }
        }), email, server, json);
        return list;
    }

    private static Command BuildDelete(ConfigService config)
    {
        var id = new Argument<Guid>("id", "ID of the key, from automaton keys list");
        var email = EmailOption();
        var server = ServerOption();
        var json = new Option<bool>("--json", "Print the result as JSON");
        var delete = new Command("delete", "Delete one of your API keys; whatever uses it stops working") { id, email, server, json };
        delete.SetHandler((Guid keyId, string mail, string? address, bool asJson) => RunAsync(asJson, async () =>
        {
            var (client, password) = Connect(config, address, "delete ID");
            using (client)
            {
                await DeleteAsync(client, mail, password, keyId);
                if (asJson) CliJson.Write(new { success = true, id = keyId });
                else Console.WriteLine($"Key {keyId} deleted.");
            }
        }), id, email, server, json);
        return delete;
    }

    internal sealed record KeyInfo(Guid Id, string Name, string Scope, DateTime CreatedAt, DateTime? LastUsedAt);

    internal static async Task<List<KeyInfo>> ListAsync(AutomatonApiClient client, string email, string password)
    {
        var token = await client.SignInWithPasswordAsync(email.Trim(), password);
        var keys = await client.GetApiKeysWithAccessTokenAsync(token);
        return keys.EnumerateArray().Select(key => new KeyInfo(
            key.GetProperty("id").GetGuid(),
            PlainText.Clean(key.GetProperty("name").GetString()),
            key.GetProperty("scope").ToString().ToLowerInvariant(),
            key.GetProperty("createdAt").GetDateTime(),
            key.TryGetProperty("lastUsedAt", out var used) && used.ValueKind == System.Text.Json.JsonValueKind.String ? used.GetDateTime() : null)).ToList();
    }

    internal static string FormatList(IReadOnlyCollection<KeyInfo> keys) => keys.Count == 0
        ? "You have no API keys."
        : string.Join(Environment.NewLine, keys.Select(key =>
            $"{key.Id}  {key.Name} ({key.Scope}), created {key.CreatedAt:yyyy-MM-dd}, {(key.LastUsedAt is { } used ? $"last used {used:yyyy-MM-dd}" : "never used")}"));

    internal static async Task DeleteAsync(AutomatonApiClient client, string email, string password, Guid id)
    {
        var token = await client.SignInWithPasswordAsync(email.Trim(), password);
        if (!await client.DeleteApiKeyWithAccessTokenAsync(token, id))
            throw new InvalidOperationException($"You have no API key with ID {id}. See automaton keys list.");
    }

    private static (AutomatonApiClient Client, string Password) Connect(ConfigService config, string? server, string usage)
    {
        var address = PasswordServer(config, server, Directory.GetCurrentDirectory());
        return (new AutomatonApiClient(address), ReadPassword(usage));
    }

    internal static string PasswordServer(ConfigService config, string? server, string directory)
    {
        if (!string.IsNullOrWhiteSpace(server)) return server;
        var address = config.ResolveContext(directory: directory, environmentName: null).Server;
        if (string.IsNullOrWhiteSpace(address))
            throw new InvalidOperationException("No server is configured. Pass --server with the API address, or run automaton login first.");
        config.RequireServerYouChose(address);
        return address;
    }

    private static string ReadPassword(string usage)
    {
        if (!Console.IsInputRedirected)
            throw new InvalidOperationException($"Pipe the password on standard input, for example: automaton keys {usage} --email E < password-file");
        var password = Console.In.ReadToEnd().TrimEnd('\r', '\n');
        return password.Length > 0 ? password : throw new InvalidOperationException("No password was read from standard input.");
    }

    private static async Task RunAsync(bool asJson, Func<Task> action)
    {
        try
        {
            await action();
            Environment.ExitCode = 0;
        }
        catch (Exception exception)
        {
            if (asJson) CliJson.Write(new { success = false, error = exception.Message });
            else AnsiConsole.MarkupLine($"[red]Error:[/] {Markup.Escape(exception.Message)}");
            Environment.ExitCode = 1;
        }
    }

    internal static int ParseScope(string scope) => scope.Trim().ToLowerInvariant() switch
    {
        "developer" => ApiKeyScopes.Developer,
        "runner" => ApiKeyScopes.Runner,
        _ => throw new InvalidOperationException("Scope must be developer or runner.")
    };

    private static Task CreateAsync(ConfigService config, string name, string email, string scope, string? path, string? server, bool asJson)
        => RunAsync(asJson, async () =>
        {
            var value = ParseScope(scope);
            var (client, password) = Connect(config, server, "create --name mcp");
            using var _ = client;
            var token = await client.SignInWithPasswordAsync(email.Trim(), password);
            var created = await client.CreateApiKeyWithAccessTokenAsync(token, name, value);
            var key = created.GetProperty("apiKey").GetString()
                ?? throw new InvalidOperationException("The server did not return an API key.");
            if (!string.IsNullOrWhiteSpace(path))
            {
                WritePrivateFile(path, key);
                if (asJson) CliJson.Write(new { success = true, name, scope, savedTo = path });
                else Console.WriteLine($"Key '{name}' saved to {path}");
            }
            else if (asJson) CliJson.Write(new { success = true, name, scope, apiKey = key });
            else Console.WriteLine(key);
        });

    /// <summary>Creates the file owner-only in one step and refuses an existing path (no symlink or reused file).</summary>
    internal static void WritePrivateFile(string path, string content)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(path, options);
        using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false));
        writer.Write(content + Environment.NewLine);
    }
}
