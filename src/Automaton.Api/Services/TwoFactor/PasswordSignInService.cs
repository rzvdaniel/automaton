using Automaton.Api.Entities;
using Automaton.Identity.TwoFactor;
using Microsoft.AspNetCore.Identity;
using TwoFactorSignInResult = Automaton.Identity.TwoFactor.SignInResult;

namespace Automaton.Api.Services;

public class PasswordSignInService(
    UserManager<ApplicationUser> userManager,
    SignInManager<ApplicationUser> signInManager,
    SecondFactorVerifier verifier)
{
    public virtual async Task<TwoFactorSignInResult> SignInAsync(string email, string password, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByEmailAsync(email) ?? await userManager.FindByNameAsync(email);
        if (user is null || user.IsDeleted)
            throw new InvalidCredentialsException();

        if (!user.LockoutEnabled && !(await userManager.SetLockoutEnabledAsync(user, true)).Succeeded)
            throw new InvalidCredentialsException();

        var passwordResult = await signInManager.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true);
        if (!passwordResult.Succeeded)
            throw new InvalidCredentialsException();

        var result = await verifier.BeginSignInAsync(user.Id, cancellationToken);
        return result.Status == SignInStatus.Refused ? throw new InvalidCredentialsException() : result;
    }
}
