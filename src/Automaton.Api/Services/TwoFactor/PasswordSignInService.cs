using Automaton.Api.Entities;
using Automaton.Api.Services.CompanySignIn;
using Automaton.Identity.TwoFactor;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TwoFactorSignInResult = Automaton.Identity.TwoFactor.SignInResult;

namespace Automaton.Api.Services;

public class PasswordSignInService(
    UserManager<ApplicationUser> userManager,
    SignInManager<ApplicationUser> signInManager,
    SecondFactorVerifier verifier,
    CompanyPasswordPolicy? companyPasswords = null)
{
    public virtual async Task<TwoFactorSignInResult> SignInAsync(string email, string password, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByEmailAsync(email) ?? await userManager.FindByNameAsync(email);
        if (user is null || user.IsDeleted)
            throw new InvalidCredentialsException();

        if (companyPasswords is not null && await companyPasswords.RefusesPasswordAsync(user.Id, cancellationToken))
            throw new InvalidCredentialsException();

        if (!user.LockoutEnabled && !(await userManager.SetLockoutEnabledAsync(user, true)).Succeeded)
            throw new InvalidCredentialsException();

        var passwordResult = await signInManager.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true);
        if (!passwordResult.Succeeded)
            throw new InvalidCredentialsException();

        var result = await verifier.BeginSignInAsync(user.Id, SignInOrigin.Password, cancellationToken);
        // The password may have been changed, or the person disabled, before there was a challenge to delete.
        if (result.Status == SignInStatus.Challenge)
        {
            var current = await userManager.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == user.Id, cancellationToken);
            if (current is null || current.SecurityStamp != user.SecurityStamp || UsersService.IsDisabled(current))
                throw new InvalidCredentialsException();
        }

        return result.Status == SignInStatus.Refused ? throw new InvalidCredentialsException() : result;
    }
}
