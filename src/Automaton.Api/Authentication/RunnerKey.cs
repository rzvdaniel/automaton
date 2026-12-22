using System.Text.RegularExpressions;
using Automaton.Api.Entities;
using Automaton.Api.Services;
using Automaton.Core.Enums;

namespace Automaton.Api.Authentication;

/// <summary>
/// What still works when the owner of an API key is disabled: only their Runners, because a machine may serve other
/// people, and only on the routes a Runner itself calls. Elsewhere a Runner key could change its owner's apps.
/// </summary>
public static partial class RunnerKey
{
    [GeneratedRegex(@"^/api/(runner-(executions|runtime|storage|health|tunnel)|host-container-executions|workflow/hub)(/|\z)", RegexOptions.IgnoreCase)]
    private static partial Regex RunnerPath();

    [GeneratedRegex(@"^/api/runners(/by-name/[^/]+|/[0-9a-f-]{36})?/?\z", RegexOptions.IgnoreCase)]
    private static partial Regex RegistrationPath();

    public static bool IsStoppedByItsOwner(ApiKeyScope scope, ApplicationUser owner, HttpRequest request) =>
        UsersService.IsDisabled(owner) && !(scope == ApiKeyScope.Runner && IsRunnerRoute(request.Method, request.Path.Value ?? string.Empty));

    internal static bool IsRunnerRoute(string method, string path) =>
        RunnerPath().IsMatch(path) || ((HttpMethods.IsGet(method) || HttpMethods.IsPut(method)) && RegistrationPath().IsMatch(path));
}
