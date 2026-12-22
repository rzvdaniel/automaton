using System.Security.Claims;
using System.Text.RegularExpressions;
using Automaton.Api.Entities;
using Automaton.Api.Services;
using Automaton.Core.Enums;

namespace Automaton.Api.Authentication;

/// <summary>
/// A Runner key is stored on its machine and carries its owner's roles, so it works only on the routes a Runner calls.
/// It keeps working when its owner is disabled, because the machine may serve other people.
/// </summary>
public static partial class RunnerKey
{
    [GeneratedRegex(@"^/api/(runner-(executions|runtime|storage|health|tunnel)|host-container-executions|workflow/hub)(/|\z)", RegexOptions.IgnoreCase)]
    private static partial Regex RunnerPath();

    [GeneratedRegex(@"^/api/runners(/by-name/[^/]+|/[0-9a-f-]{36})?/?\z", RegexOptions.IgnoreCase)]
    private static partial Regex RegistrationPath();

    /// <summary>Why this key may not make this request, or null when it may.</summary>
    public static string? Refusal(ApiKeyScope scope, ApplicationUser owner, HttpRequest request)
    {
        if (scope == ApiKeyScope.Runner)
            return IsRunnerRoute(request.Method, request.Path.Value ?? string.Empty) ? null : "A Runner's API key works only for the Runner itself.";
        return UsersService.IsDisabled(owner) ? "The owner of this API key is disabled." : null;
    }

    /// <summary>The key's id when a Runner is calling; null for people and other keys.</summary>
    public static Guid? IdOf(ClaimsPrincipal? caller)
    {
        if (caller?.FindFirst("api_key_scope")?.Value != nameof(ApiKeyScope.Runner)) return null;
        return Guid.TryParse(caller.FindFirst("api_key_id")?.Value, out var id) ? id : Guid.Empty;
    }

    internal static bool IsRunnerRoute(string method, string path) =>
        RunnerPath().IsMatch(path) || ((HttpMethods.IsGet(method) || HttpMethods.IsPut(method)) && RegistrationPath().IsMatch(path));
}
