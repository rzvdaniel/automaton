using System.Security.Claims;
using Automaton.Api.Services;

namespace Automaton.Api.Authentication;

public static class InteractiveSessionPolicy
{
    public const string Name = "InteractiveSession";

    public static bool IsAllowed(ClaimsPrincipal user)
        => user.FindFirst("api_key_scope") is null && user.FindFirst(PrivateAppAuthConstants.ScopeClaim) is null;
}
