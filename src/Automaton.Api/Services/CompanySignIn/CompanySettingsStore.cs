using Automaton.Api.Data;
using Automaton.Api.Authentication;
using Automaton.Api.Entities;
using Automaton.Identity.CompanySignIn;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Automaton.Api.Services.CompanySignIn;

public sealed class CompanySettingsStore(ApplicationDbContext db, CompanySecretProtector protector, TimeProvider time, IOptionsMonitorCache<OpenIdConnectOptions> optionsCache)
{
    public Task<CompanySignInSettings?> GetWorkingAsync(CancellationToken token) =>
        db.CompanySignInSettings.FirstOrDefaultAsync(x => x.IsWorking, token);

    public Task<CompanySignInSettings?> GetWaitingAsync(CancellationToken token) =>
        db.CompanySignInSettings.FirstOrDefaultAsync(x => !x.IsWorking, token);

    public async Task<CompanySignInSettings> SaveWaitingAsync(
        CompanyProvider provider, string tenant, string clientId, string secret, Guid userId, CancellationToken token)
    {
        var row = await GetWaitingAsync(token);
        if (row is null)
        {
            row = new CompanySignInSettings { Id = Guid.NewGuid(), IsWorking = false };
            db.CompanySignInSettings.Add(row);
        }
        Fill(row, provider, tenant, clientId, secret, userId);
        row.LastTestAt = null;
        row.LastTestPassed = null;
        row.LastTestError = null;
        row.RequireForEveryone = false;
        await db.SaveChangesAsync(token);
        ForgetProviderOptions();
        return row;
    }

    public async Task RecordTestAsync(Guid settingsId, bool passed, string? error, CancellationToken token)
    {
        var row = await db.CompanySignInSettings.FirstOrDefaultAsync(x => x.Id == settingsId && !x.IsWorking, token);
        if (row is null) return;
        row.LastTestAt = time.GetUtcNow().UtcDateTime;
        row.LastTestPassed = passed;
        row.LastTestError = passed ? null : error;
        await db.SaveChangesAsync(token);
    }

    public async Task<int> PeopleToUnlinkAsync(CompanySignInSettings waiting, CancellationToken token)
    {
        var working = await GetWorkingAsync(token);
        return working is null || !ChangesCompany(working, waiting) ? 0 : await ActiveLinks().CountAsync(token);
    }

    private static bool ChangesCompany(CompanySignInSettings working, CompanySignInSettings waiting) =>
        working.Provider != waiting.Provider || !string.Equals(working.TenantOrDomain, waiting.TenantOrDomain, StringComparison.OrdinalIgnoreCase);

    private IQueryable<UserCompanyLink> ActiveLinks() =>
        db.UserCompanyLinks.Where(l => !l.ProviderUserId.StartsWith(UserCompanyLink.UnlinkedPrefix));

    private async Task<int> UnlinkEveryoneAsync(CancellationToken token)
    {
        var links = await ActiveLinks().ToListAsync(token);
        foreach (var link in links)
        {
            link.ProviderUserId = UserCompanyLink.UnlinkedMarker(link.UserId);
            link.PasswordAllowed = false;
            link.ProtectedProviderRefreshToken = null;
        }
        await db.SaveChangesAsync(token);
        var users = links.Select(l => l.UserId).ToList();
        await db.LoginChallenges.Where(c => users.Contains(c.UserId)).ExecuteDeleteAsync(token);
        await StudioSession.EndAsync(db, t => users.Contains(t.UserId), token);
        return links.Count;
    }

    public async Task<int?> PromoteWaitingAsync(Guid settingsId, CancellationToken token)
    {
        var waiting = await db.CompanySignInSettings.FirstOrDefaultAsync(x => x.Id == settingsId && !x.IsWorking, token);
        if (waiting is null) return null;
        var working = await GetWorkingAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var unlinked = working is not null && ChangesCompany(working, waiting) ? await UnlinkEveryoneAsync(token) : 0;
        if (working is null)
        {
            waiting.IsWorking = true;
        }
        else
        {
            working.Provider = waiting.Provider;
            working.TenantOrDomain = waiting.TenantOrDomain;
            working.ClientId = waiting.ClientId;
            working.ProtectedClientSecret = waiting.ProtectedClientSecret;
            working.UpdatedByUserId = waiting.UpdatedByUserId;
            working.UpdatedAt = waiting.UpdatedAt;
            working.LastTestAt = time.GetUtcNow().UtcDateTime;
            working.LastTestPassed = true;
            working.LastTestError = null;
            db.CompanySignInSettings.Remove(waiting);
        }
        waiting.LastTestAt = time.GetUtcNow().UtcDateTime;
        waiting.LastTestPassed = true;
        waiting.LastTestError = null;
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        ForgetProviderOptions();
        return unlinked;
    }

    public async Task<bool> TurnOffAsync(CancellationToken token)
    {
        var rows = await db.CompanySignInSettings.ToListAsync(token);
        if (rows.Count == 0) return false;
        db.CompanySignInSettings.RemoveRange(rows);
        await db.SaveChangesAsync(token);
        ForgetProviderOptions();
        return true;
    }

    public async Task<bool> SetRequireAsync(bool require, CancellationToken token)
    {
        var working = await GetWorkingAsync(token);
        if (working is null) return false;
        working.RequireForEveryone = require;
        await db.SaveChangesAsync(token);
        return true;
    }

    public Task<bool> AnySystemAdministratorHasPasswordAsync(CancellationToken token) =>
        db.UserRoles
            .Join(db.Roles, ur => ur.RoleId, r => r.Id, (ur, r) => new { ur.UserId, r.Name })
            .Where(x => x.Name == Enums.UserRole.SystemAdministrator)
            .Join(db.Users, x => x.UserId, u => u.Id, (x, u) => u)
            .AnyAsync(u => u.PasswordHash != null, token);

    private void ForgetProviderOptions()
    {
        optionsCache.TryRemove(CompanySignInPaths.TestScheme);
        optionsCache.TryRemove(CompanySignInPaths.LoginScheme);
    }

    public string ReadSecret(CompanySignInSettings row) => protector.Unprotect(row.ProtectedClientSecret);

    private void Fill(CompanySignInSettings row, CompanyProvider provider, string tenant, string clientId, string secret, Guid userId)
    {
        row.Provider = provider.ToString();
        row.TenantOrDomain = tenant.Trim();
        row.ClientId = clientId.Trim();
        row.ProtectedClientSecret = protector.Protect(secret);
        row.UpdatedByUserId = userId;
        row.UpdatedAt = time.GetUtcNow().UtcDateTime;
    }
}
