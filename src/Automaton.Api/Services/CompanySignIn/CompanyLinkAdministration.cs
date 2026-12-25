using Automaton.Api.Authentication;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services.CompanySignIn;

public sealed class CompanyLinkAdministration(ApplicationDbContext db)
{
    public async Task<CompanyLinkStatus> StatusAsync(Guid userId, CancellationToken token)
    {
        var link = await db.UserCompanyLinks.FirstOrDefaultAsync(l => l.UserId == userId && !l.ProviderUserId.StartsWith(UserCompanyLink.UnlinkedPrefix), token);
        return new CompanyLinkStatus(link is not null, link?.PasswordAllowed ?? false);
    }

    public async Task<bool> SetPasswordAllowedAsync(Guid userId, bool allowed, CancellationToken token)
    {
        var link = await db.UserCompanyLinks.FirstOrDefaultAsync(l => l.UserId == userId, token);
        if (link is null) return false;
        link.PasswordAllowed = allowed;
        await db.SaveChangesAsync(token);
        if (!allowed && !await CompanyPasswordPolicy.IsSystemAdministratorAsync(db, userId, token)) await EndPasswordSignInsAsync(userId, token);
        return true;
    }

    public async Task<bool> UnlinkAsync(Guid userId, CancellationToken token)
    {
        var link = await db.UserCompanyLinks.FirstOrDefaultAsync(l => l.UserId == userId && !l.ProviderUserId.StartsWith(UserCompanyLink.UnlinkedPrefix), token);
        if (link is null) return false;
        link.ProviderUserId = UserCompanyLink.UnlinkedMarker(userId);
        link.PasswordAllowed = false;
        link.ProtectedProviderRefreshToken = null;
        await db.SaveChangesAsync(token);
        await db.LoginChallenges.Where(c => c.UserId == userId).ExecuteDeleteAsync(token);
        await StudioSession.EndAsync(db, t => t.UserId == userId, token);
        return true;
    }

    public async Task EndPasswordSignInsAsync(Guid userId, CancellationToken token)
    {
        await db.LoginChallenges.Where(c => c.UserId == userId && c.SignInOrigin == SignInOrigin.Password).ExecuteDeleteAsync(token);
        await StudioSession.EndAsync(db, t => t.UserId == userId && t.SignInOrigin == SignInOrigin.Password, token);
    }

    public async Task EndPasswordSignInsOfEveryoneButAdministratorsAsync(CancellationToken token)
    {
        var administrators = db.UserRoles
            .Join(db.Roles, ur => ur.RoleId, r => r.Id, (ur, r) => new { ur.UserId, r.Name })
            .Where(x => x.Name == Enums.UserRole.SystemAdministrator)
            .Select(x => x.UserId);
        await db.LoginChallenges.Where(c => c.SignInOrigin == SignInOrigin.Password && !administrators.Contains(c.UserId)).ExecuteDeleteAsync(token);
        await StudioSession.EndAsync(db, t => t.SignInOrigin == SignInOrigin.Password && !administrators.Contains(t.UserId), token);
    }
}
