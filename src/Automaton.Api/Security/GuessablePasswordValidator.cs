using Automaton.Api.Entities;
using Microsoft.AspNetCore.Identity;

namespace Automaton.Api.Security;

/// <summary>Refuses a password that is a well-known word, or the person's own name or email address, dressed up with digits and symbols.</summary>
public sealed class GuessablePasswordValidator : IPasswordValidator<ApplicationUser>
{
    private static readonly HashSet<string> Words = new(StringComparer.Ordinal)
    {
        "password", "passwort", "contrasena", "parola", "passphrase", "secret", "qwerty", "qwertyuiop", "qwertz", "azerty", "asdfghjkl",
        "abc", "abcd", "abcdef", "admin", "administrator", "root", "user", "test", "guest", "default", "changeme", "letmein",
        "welcome", "iloveyou", "monkey", "dragon", "sunshine", "princess", "football", "summer", "winter", "spring", "autumn", "automaton"
    };

    public Task<IdentityResult> ValidateAsync(UserManager<ApplicationUser> manager, ApplicationUser user, string? password)
    {
        var core = Letters(password);
        var guessable = password?.Distinct().Count() < 5
            || (core.Length > 0 && (Words.Contains(core) || core == Letters(user.Name) || core == Letters(user.Email?.Split('@')[0])));
        return Task.FromResult(guessable
            ? IdentityResult.Failed(new IdentityError
            {
                Code = "PasswordTooGuessable",
                Description = "This password is easy to guess. Use several unrelated words or a password manager."
            })
            : IdentityResult.Success);
    }

    // "Password123!" and "P4ssw0rd2026!" both become "password".
    private static string Letters(string? text)
    {
        var trimmed = (text ?? string.Empty).ToLowerInvariant().TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9', '!', '?', '.', '#', '$', '@', '*', '-', '_');
        return string.Concat(trimmed.Select(c => c switch { '0' => 'o', '1' => 'i', '3' => 'e', '4' or '@' => 'a', '5' or '$' => 's', '7' => 't', _ => c })
            .Where(char.IsLetter));
    }
}
