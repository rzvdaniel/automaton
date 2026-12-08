using System.ComponentModel.DataAnnotations;

namespace Automaton.Api.Models;

public static class LoginStatuses
{
    public const string SignedIn = "signedIn";
    public const string Challenge = "challenge";
}

public sealed class LoginResponse
{
    public string Status { get; set; } = LoginStatuses.SignedIn;
    public string? Challenge { get; set; }
    public string[]? Methods { get; set; }
    public string? AccessToken { get; set; }
    public string? RefreshToken { get; set; }
    public long? Expires { get; set; }
    public string? UserId { get; set; }
}

public sealed class TwoFactorChallengeRequest
{
    [Required] public string Challenge { get; set; } = string.Empty;
    [Required] public string Kind { get; set; } = string.Empty;
    [Required] public string Code { get; set; } = string.Empty;
}

public sealed class TwoFactorCodeRequest
{
    [Required] public string Code { get; set; } = string.Empty;
}

public sealed class TwoFactorEnrolmentStartResponse
{
    public string Secret { get; set; } = string.Empty;
    public string OtpAuthUri { get; set; } = string.Empty;
}

public sealed class TwoFactorRecoveryCodesResponse
{
    public string[] RecoveryCodes { get; set; } = [];
}

public sealed class TwoFactorStatusResponse
{
    public bool Enabled { get; set; }
}
