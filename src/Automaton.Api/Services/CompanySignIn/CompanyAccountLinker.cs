using Automaton.Api.Authentication;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Identity.CompanySignIn;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services.CompanySignIn;

public sealed record CompanyOutcome(Guid? UserId, string? RefusalReason)
{
    public bool Accepted => RefusalReason is null;

    public static CompanyOutcome Allowed(Guid userId) => new(userId, null);

    public static CompanyOutcome Refused(string reason) => new(null, reason);
}

public sealed class CompanyAccountLinker(ApplicationDbContext db, TimeProvider time)
{
    public async Task<CompanyOutcome> SignInAsync(CompanyIdentity identity, CancellationToken token)
    {
        var provider = identity.Provider.ToString();
        var link = await db.UserCompanyLinks.AsNoTracking()
            .FirstOrDefaultAsync(l => l.Provider == provider && l.ProviderUserId == identity.ProviderUserId, token);
        if (link is not null) return await ExistingLinkAsync(link, token);
        return await LinkByEmailAsync(identity, token);
    }

    public async Task<CompanyOutcome> LinkSignedInAsync(CompanyIdentity identity, Guid userId, Guid sessionId, CancellationToken token)
    {
        if (!await StudioSession.IsAliveAsync(db, sessionId, userId, token)) return CompanyOutcome.Refused("link-request-not-from-this-session");
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, token);
        if (user is null || user.IsDeleted || UsersService.IsDisabled(user)) return CompanyOutcome.Refused("disabled-account");
        if (await db.UserCompanyLinks.AnyAsync(l => l.UserId == userId, token)) return CompanyOutcome.Refused("already-linked");
        return await WriteLinkAsync(identity, user, confirmEmail: false, token);
    }

    private async Task<CompanyOutcome> ExistingLinkAsync(UserCompanyLink link, CancellationToken token)
    {
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == link.UserId, token);
        if (user is null || user.IsDeleted) return CompanyOutcome.Refused("unknown-person");
        return UsersService.IsDisabled(user) ? CompanyOutcome.Refused("disabled-account") : CompanyOutcome.Allowed(user.Id);
    }

    private async Task<CompanyOutcome> LinkByEmailAsync(CompanyIdentity identity, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(identity.Email)) return CompanyOutcome.Refused("unverified-address");
        var normalized = identity.Email.Trim().ToUpperInvariant();
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.NormalizedEmail == normalized, token);
        if (user is null || user.IsDeleted) return CompanyOutcome.Refused("unknown-person");
        if (UsersService.IsDisabled(user)) return CompanyOutcome.Refused("disabled-account");
        if (!user.EmailConfirmed && !IsPendingInvitation(user)) return CompanyOutcome.Refused("address-not-confirmed");
        if (await IsSystemAdministratorAsync(user.Id, token)) return CompanyOutcome.Refused("system-administrator-not-linked-by-email");
        if (await db.UserCompanyLinks.AnyAsync(l => l.UserId == user.Id, token)) return CompanyOutcome.Refused("already-linked-to-another-identity");
        return await WriteLinkAsync(identity, user, confirmEmail: true, token);
    }

    private async Task<CompanyOutcome> WriteLinkAsync(CompanyIdentity identity, ApplicationUser user, bool confirmEmail, CancellationToken token)
    {
        var provider = identity.Provider.ToString();
        if (await db.UserCompanyLinks.AnyAsync(l => l.Provider == provider && l.ProviderUserId == identity.ProviderUserId, token))
            return CompanyOutcome.Refused("already-linked-to-another-person");

        var now = time.GetUtcNow().UtcDateTime;
        db.UserCompanyLinks.Add(new UserCompanyLink
        {
            UserId = user.Id,
            Provider = provider,
            ProviderUserId = identity.ProviderUserId,
            TenantOrDomain = identity.TenantOrDomain,
            LinkedAt = now,
            LastCheckedAt = now
        });
        try
        {
            await db.SaveChangesAsync(token);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return CompanyOutcome.Refused("link-lost-a-race");
        }

        if (confirmEmail) await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailConfirmed, true), token);
        if (!await IsSystemAdministratorAsync(user.Id, token)) await EndPasswordSignInsAsync(user.Id, token);
        return CompanyOutcome.Allowed(user.Id);
    }

    private async Task EndPasswordSignInsAsync(Guid userId, CancellationToken token)
    {
        await db.LoginChallenges.Where(c => c.UserId == userId && c.SignInOrigin == SignInOrigin.Password).ExecuteDeleteAsync(token);
        await StudioSession.EndAsync(db, t => t.UserId == userId && t.SignInOrigin == SignInOrigin.Password, token);
    }

    private static bool IsPendingInvitation(ApplicationUser user) =>
        user.RegistrationProvider == Constants.RegistrationProviders.Invitation && string.IsNullOrEmpty(user.PasswordHash);

    private Task<bool> IsSystemAdministratorAsync(Guid userId, CancellationToken token) =>
        db.UserRoles
            .Join(db.Roles, ur => ur.RoleId, r => r.Id, (ur, r) => new { ur.UserId, r.Name })
            .AnyAsync(x => x.UserId == userId && x.Name == UserRole.SystemAdministrator, token);
}
