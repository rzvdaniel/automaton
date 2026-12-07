using Automaton.Identity.TwoFactor;

namespace Automaton.Api.Models;

public static class LoginResponses
{
    public static LoginResponse SignedIn(SessionGrant grant) => new()
    {
        Status = LoginStatuses.SignedIn,
        AccessToken = grant.AccessToken,
        Expires = new DateTimeOffset(DateTime.SpecifyKind(grant.ExpiresAt, DateTimeKind.Utc)).ToUnixTimeSeconds(),
        UserId = grant.UserId.ToString()
    };

    public static LoginResponse Challenge(string challenge) => new()
    {
        Status = LoginStatuses.Challenge,
        Challenge = challenge,
        Methods = SignInResult.Methods
    };
}
