using System.Security.Cryptography;

namespace Automaton.Identity.TwoFactor;

internal static class RecoveryCodes
{
    public static string New() => TotpAlgorithm.Base32Encode(RandomNumberGenerator.GetBytes(16));

    public static string HashOf(string code)
        => LoginChallenges.Hash(code.Replace("-", "").Replace(" ", "").ToUpperInvariant());
}
