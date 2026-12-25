using Automaton.Api.Data;
using Automaton.Api.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class TwoFactorDataTests
{
    private SqliteConnection connection = null!;
    private DbContextOptions<ApplicationDbContext> options = null!;
    private Guid userId;

    [SetUp]
    public async Task SetUp()
    {
        connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();
        userId = Guid.NewGuid();
        db.Users.Add(new ApplicationUser { Id = userId, UserName = "u", Email = "u@example.com", PublicUsername = "u" });
        await db.SaveChangesAsync();
    }

    [TearDown]
    public async Task TearDown() => await connection.DisposeAsync();

    [Test]
    public async Task ChallengeConsumedTwice_ChangesOneRow()
    {
        var challenge = new LoginChallenge { Id = Guid.NewGuid(), TokenHash = "t", UserId = userId, Purpose = "signin", SignInOrigin = SignInOrigin.Password, ExpiresAt = DateTime.UtcNow.AddMinutes(5) };
        await Seed(db => db.LoginChallenges.Add(challenge));

        var changed = await Race(db => db.LoginChallenges
            .Where(c => c.Id == challenge.Id && c.ConsumedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ConsumedAt, DateTime.UtcNow)));

        Assert.That(changed, Is.EqualTo(new[] { 1, 0 }).Or.EqualTo(new[] { 0, 1 }));
    }

    [Test]
    public async Task RecoveryCodeUsedTwice_ChangesOneRow()
    {
        var code = new TwoFactorRecoveryCode { Id = Guid.NewGuid(), UserId = userId, CodeHash = "h" };
        await Seed(db => db.TwoFactorRecoveryCodes.Add(code));

        var changed = await Race(db => db.TwoFactorRecoveryCodes
            .Where(c => c.Id == code.Id && c.UsedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.UsedAt, DateTime.UtcNow)));

        Assert.That(changed.Sum(), Is.EqualTo(1));
    }

    [Test]
    public async Task TimeStepAcceptedTwice_ChangesOneRow()
    {
        await Seed(db => db.UserTwoFactors.Add(new UserTwoFactor { UserId = userId, State = UserTwoFactorState.Enabled, ProtectedSecret = "s", LastAcceptedTimeStep = 10 }));

        var changed = await Race(db => db.UserTwoFactors
            .Where(t => t.UserId == userId && t.State == UserTwoFactorState.Enabled && (t.LastAcceptedTimeStep == null || t.LastAcceptedTimeStep < 11))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.LastAcceptedTimeStep, 11L)));

        Assert.That(changed.Sum(), Is.EqualTo(1));
    }

    [Test]
    public async Task UserWithoutRows_HasNoTwoFactor()
    {
        await using var db = new ApplicationDbContext(options);
        Assert.That(await db.UserTwoFactors.AnyAsync(), Is.False);
        Assert.That(await db.TwoFactorRecoveryCodes.AnyAsync(), Is.False);
        Assert.That(await db.LoginChallenges.AnyAsync(), Is.False);
    }

    [Test]
    public async Task DuplicateRecoveryCodeHash_IsRejected()
    {
        await Seed(db => db.TwoFactorRecoveryCodes.Add(new TwoFactorRecoveryCode { Id = Guid.NewGuid(), UserId = userId, CodeHash = "same" }));
        await using var db = new ApplicationDbContext(options);
        db.TwoFactorRecoveryCodes.Add(new TwoFactorRecoveryCode { Id = Guid.NewGuid(), UserId = userId, CodeHash = "same" });
        Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Test]
    public async Task DuplicateChallengeTokenHash_IsRejected()
    {
        LoginChallenge Make() => new() { Id = Guid.NewGuid(), TokenHash = "same", UserId = userId, Purpose = "signin", SignInOrigin = SignInOrigin.Password, ExpiresAt = DateTime.UtcNow };
        await Seed(db => db.LoginChallenges.Add(Make()));
        await using var db = new ApplicationDbContext(options);
        db.LoginChallenges.Add(Make());
        Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    private async Task Seed(Action<ApplicationDbContext> add)
    {
        await using var db = new ApplicationDbContext(options);
        add(db);
        await db.SaveChangesAsync();
    }

    private async Task<int[]> Race(Func<ApplicationDbContext, Task<int>> update)
    {
        await using var first = new ApplicationDbContext(options);
        await using var second = new ApplicationDbContext(options);
        return [await update(first), await update(second)];
    }
}
