using System.Security.Claims;
using Automaton.Api.Enums;
using Automaton.Core.Enums;

namespace Automaton.Api.Authentication;

// An ordinary key could deploy a request and then approve it itself.
public static class AppConnectionDecision
{
    public const string PolicyName = "AppConnectionDecision";

    public static bool IsAllowed(ClaimsPrincipal user)
        => InteractiveSessionPolicy.IsAllowed(user)
            || user.FindFirst("api_key_scope")?.Value == nameof(ApiKeyScope.PermissionsAdmin) && user.IsInRole(UserRole.SystemAdministrator);
}
