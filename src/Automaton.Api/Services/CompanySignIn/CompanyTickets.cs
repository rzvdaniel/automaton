using System.Security.Cryptography;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Identity.TwoFactor;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services.CompanySignIn;

public sealed class CompanyTickets(ApplicationDbContext db, TimeProvider time)
{
    private const string Purpose = "company-ticket";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);

    public async Task<string> IssueAsync(Guid userId, CancellationToken token)
    {
        var now = time.GetUtcNow().UtcDateTime;
        await db.LoginChallenges.Where(c => c.UserId == userId && c.Purpose == Purpose && (c.ExpiresAt <= now || c.ConsumedAt != null)).ExecuteDeleteAsync(token);
        var ticket = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        db.LoginChallenges.Add(new LoginChallenge
        {
            Id = Guid.NewGuid(),
            TokenHash = LoginChallenges.Hash(ticket),
            UserId = userId,
            Purpose = Purpose,
            SignInOrigin = SignInOrigin.Company,
            ExpiresAt = now + Lifetime
        });
        await db.SaveChangesAsync(token);
        return ticket;
    }

    public async Task<Guid?> RedeemAsync(string? ticket, CancellationToken token)
    {
        if (string.IsNullOrEmpty(ticket)) return null;
        var hash = LoginChallenges.Hash(ticket);
        var now = time.GetUtcNow().UtcDateTime;
        var row = await db.LoginChallenges.AsNoTracking()
            .FirstOrDefaultAsync(c => c.TokenHash == hash && c.Purpose == Purpose && c.ConsumedAt == null && c.ExpiresAt > now, token);
        if (row is null) return null;
        var used = await db.LoginChallenges.Where(c => c.Id == row.Id && c.ConsumedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ConsumedAt, now), token);
        return used == 1 ? row.UserId : null;
    }
}
