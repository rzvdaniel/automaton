using Automaton.Api.Data;
using Automaton.Api.Enums;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services.CompanySignIn;

public sealed class CompanyPasswordPolicy(ApplicationDbContext db)
{
    public async Task<bool> RefusesPasswordAsync(Guid userId, CancellationToken token)
    {
        var working = await db.CompanySignInSettings.AsNoTracking().FirstOrDefaultAsync(x => x.IsWorking, token);
        if (working is null) return false;
        var link = await db.UserCompanyLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == userId, token);
        var refused = working.RequireForEveryone || link is { PasswordAllowed: false };
        return refused && !await IsSystemAdministratorAsync(db, userId, token);
    }

    public static Task<bool> IsSystemAdministratorAsync(ApplicationDbContext db, Guid userId, CancellationToken token) =>
        db.UserRoles
            .Join(db.Roles, ur => ur.RoleId, r => r.Id, (ur, r) => new { ur.UserId, r.Name })
            .AnyAsync(x => x.UserId == userId && x.Name == UserRole.SystemAdministrator, token);
}
