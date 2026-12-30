using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Automaton.Core.Models;

public sealed class ApplicationOfferDeclaration
{
    public string Name { get; set; } = string.Empty;

    public string Summary { get; set; } = string.Empty;

    public string? Cannot { get; set; }

    public bool Sensitive { get; set; }

    public List<ApplicationOfferRule> Allow { get; set; } = [];

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class ApplicationOfferRule
{
    public List<string> Methods { get; set; } = [];

    public string Path { get; set; } = string.Empty;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class ApplicationConnectionDeclaration
{
    public string Name { get; set; } = string.Empty;

    public string App { get; set; } = string.Empty;

    public string Offer { get; set; } = string.Empty;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public static class ApplicationConnections
{
    public const int MaxEntries = 10;
    public const int MaxRules = 20;
    public const int MaxTextLength = 200;
    public static readonly IReadOnlyList<string> Methods = ["GET", "HEAD", "POST", "PUT", "PATCH", "DELETE"];

    public static string UrlVariable(string name) => name + "_URL";
    public static string TokenVariable(string name) => name + "_TOKEN";

    public static IReadOnlyList<string> Rules(ApplicationOfferDeclaration offer)
        => offer.Allow.SelectMany(rule => rule.Methods.Select(method => $"{method} {rule.Path}"))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    public static bool Allows(IEnumerable<string> rules, string method, string path)
        => rules.Any(rule => rule.StartsWith(method + " ", StringComparison.Ordinal) && Matches(rule[(method.Length + 1)..], path));

    private static bool Matches(string pattern, string path)
        => pattern.EndsWith("/*", StringComparison.Ordinal) ? path.StartsWith(pattern[..^1], StringComparison.Ordinal) : path == pattern;

    public static bool IsPlainPath(string path)
        => path.StartsWith('/') && !path.Contains("//", StringComparison.Ordinal)
            && path.All(c => char.IsAsciiLetterOrDigit(c) || "-._~!$&'()*+,=:@/".Contains(c))
            && !path.Split('/').Any(segment => segment is "." or "..");

    public static bool PathsOverlap(string first, string second) => Covers(first, second) || Covers(second, first);

    private static bool Covers(string pattern, string other)
    {
        if (!pattern.EndsWith("/*", StringComparison.Ordinal)) return pattern.Equals(other, StringComparison.OrdinalIgnoreCase);
        var folder = pattern[..^1];
        return (other + "/").StartsWith(folder, StringComparison.OrdinalIgnoreCase);
    }

    public static void Validate(ApplicationContract contract, ICollection<string> errors)
    {
        ValidateOffers(contract.Offers ?? [], errors);
        ValidateConnections(contract, contract.Connections ?? [], errors);
    }

    private static void ValidateOffers(List<ApplicationOfferDeclaration> offers, ICollection<string> errors)
    {
        if (offers.Count > MaxEntries) errors.Add($"offers can declare at most {MaxEntries} entries");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var offer in offers)
        {
            if (!IsSlug(offer?.Name))
            {
                errors.Add("offers[].name must be small letters, digits and hyphens, at most 60, starting with a letter");
                continue;
            }
            if (!names.Add(offer!.Name)) errors.Add($"offers declares '{offer.Name}' more than once");
            if (!IsPlainText(offer.Summary)) errors.Add($"offers.{offer.Name}.summary must be one line of 1-{MaxTextLength} characters");
            if (offer.Cannot is not null && !IsPlainText(offer.Cannot)) errors.Add($"offers.{offer.Name}.cannot must be one line of 1-{MaxTextLength} characters");
            ValidateRules(offer, errors);
        }
    }

    private static void ValidateRules(ApplicationOfferDeclaration offer, ICollection<string> errors)
    {
        if (offer.Allow is not { Count: > 0 and <= MaxRules })
        {
            errors.Add($"offers.{offer.Name}.allow needs 1-{MaxRules} entries");
            return;
        }
        foreach (var rule in offer.Allow)
        {
            if (rule?.Methods is not { Count: > 0 } || rule.Methods.Any(method => !Methods.Contains(method, StringComparer.Ordinal)))
                errors.Add($"offers.{offer.Name}.allow[].methods must list one or more of {string.Join(", ", Methods)}");
            if (!ApplicationContractValidator.IsValidOpenPath(rule?.Path) || rule!.Path.Split('/').Contains("."))
                errors.Add($"offers.{offer.Name}.allow path '{rule?.Path}' must start with / and be a plain path, optionally ending in /*");
        }
    }

    private static void ValidateConnections(
        ApplicationContract contract, List<ApplicationConnectionDeclaration> connections, ICollection<string> errors)
    {
        if (connections.Count == 0) return;
        if (connections.Count > MaxEntries) errors.Add($"connections can declare at most {MaxEntries} entries");
        if (contract.IsStaticSite) errors.Add("connections need an app that runs; a static site cannot keep a token");
        if (contract.Compose is not null) errors.Add("connections need an app with a runtime.command; a Compose app receives no secrets, so no token either");
        var taken = VariablesOf(contract);
        foreach (var connection in connections)
        {
            if (connection is null || !ApplicationSecretNames.IsValidName(UrlVariable(connection.Name)) || !ApplicationSecretNames.IsValidName(connection.Name)
                || connection.Name.Length > 60)
            {
                errors.Add("connections[].name must be capital letters, digits and underscores, at most 60, not starting with a digit or AUTOMATON_");
                continue;
            }
            foreach (var variable in new[] { UrlVariable(connection.Name), TokenVariable(connection.Name) })
                if (!taken.Add(variable)) errors.Add($"connections.{connection.Name}: {variable} is already used by a secret, a setting or another connection");
            if (!IsSlug(connection.App)) errors.Add($"connections.{connection.Name}.app must be small letters, digits and hyphens, at most 60, starting with a letter");
            if (!IsSlug(connection.Offer)) errors.Add($"connections.{connection.Name}.offer must be the name of an offer");
        }
    }

    private static HashSet<string?> VariablesOf(ApplicationContract contract)
        => (contract.Secrets ?? []).Select(secret => secret?.Name)
            .Concat((contract.Settings ?? []).Select(setting => setting?.Name)).ToHashSet(StringComparer.Ordinal);

    private static bool IsSlug(string? value)
        => value is { Length: > 0 and <= 60 } && value[0] is >= 'a' and <= 'z'
            && value.All(c => c is '-' or (>= 'a' and <= 'z') or (>= '0' and <= '9'));

    private static bool IsPlainText(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= MaxTextLength
            && value.All(c => char.GetUnicodeCategory(c) is not (UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse));
}
