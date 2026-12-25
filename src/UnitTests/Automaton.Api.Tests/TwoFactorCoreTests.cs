using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Identity.TwoFactor;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class TwoFactorCoreTests
{
    private SqliteConnection connection = null!;
    private DbContextOptions<ApplicationDbContext> options = null!;
    private TestClock clock = null!;
    private FakeSessions sessions = null!;
    private FakeAudit audit = null!;
    private FakeProtector protector = null!;
    private TwoFactorOptions settings = null!;
    private Guid userId;
    private byte[] secret = null!;

    [SetUp]
    public async Task SetUp()
    {
        connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using (var db = new ApplicationDbContext(options))
            await db.Database.EnsureCreatedAsync();

        clock = new TestClock(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        sessions = new FakeSessions();
        audit = new FakeAudit();
        protector = new FakeProtector();
        settings = new TwoFactorOptions();
        userId = await AddUser("user");
    }

    [TearDown]
    public async Task TearDown() => await connection.DisposeAsync();

    [Test]
    public async Task NoTwoFactor_SignsInDirectly()
    {
        var result = await Run(c => c.Verifier.BeginSignInAsync(userId, SignInOrigin.Password, default));

        Assert.That(result.Status, Is.EqualTo(SignInStatus.SignedIn));
        Assert.That(sessions.Issued, Is.EqualTo(1));
    }

    [Test]
    public async Task RightCode_GivesChallengeThenSession()
    {
        await Enrol();

        var token = await Challenge();
        var result = await Verify(token, CurrentCode());

        Assert.That(result.Status, Is.EqualTo(SignInStatus.SignedIn));
        Assert.That(result.Grant, Is.Not.Null);
    }

    [Test]
    public async Task WrongCode_IsRefusedAndCounted()
    {
        await Enrol();

        var result = await Verify(await Challenge(), "000000");

        Assert.That(result.Status, Is.EqualTo(SignInStatus.Refused));
        Assert.That((await Factor()).FailedAttempts, Is.EqualTo(1));
        Assert.That(sessions.Issued, Is.EqualTo(0));
    }

    [Test]
    public async Task ReplayedStep_IsRefused()
    {
        await Enrol();
        var code = CurrentCode();
        await Verify(await Challenge(), code);

        var result = await Verify(await Challenge(), code);

        Assert.That(result.Status, Is.EqualTo(SignInStatus.Refused));
    }

    [Test]
    public async Task PhoneOneStepAhead_IsAccepted()
    {
        await Enrol();

        var result = await Verify(await Challenge(), CodeAtOffset(1));

        Assert.That(result.Status, Is.EqualTo(SignInStatus.SignedIn));
    }

    [Test]
    public async Task PhoneTwoStepsAhead_IsRefused()
    {
        await Enrol();

        var result = await Verify(await Challenge(), CodeAtOffset(2));

        Assert.That(result.Status, Is.EqualTo(SignInStatus.Refused));
    }

    [Test]
    public async Task RecoveryCode_WorksOnce()
    {
        var codes = await Enrol();

        var first = await Verify(await Challenge(), codes[0], SecondFactorVerifier.RecoveryKind);
        var second = await Verify(await Challenge(), codes[0], SecondFactorVerifier.RecoveryKind);

        Assert.That(first.Status, Is.EqualTo(SignInStatus.SignedIn));
        Assert.That(second.Status, Is.EqualTo(SignInStatus.Refused));
    }

    [Test]
    public async Task ExpiredChallenge_IsRefused()
    {
        await Enrol();
        var token = await Challenge();
        clock.Advance(settings.ChallengeLifetime + TimeSpan.FromSeconds(1));

        var result = await Verify(token, CurrentCode());

        Assert.That(result.Status, Is.EqualTo(SignInStatus.Refused));
    }

    [Test]
    public async Task ReusedChallenge_IsRefused()
    {
        await Enrol();
        var token = await Challenge();
        await Verify(token, CurrentCode());
        clock.Advance(TimeSpan.FromSeconds(30));

        var result = await Verify(token, CurrentCode());

        Assert.That(result.Status, Is.EqualTo(SignInStatus.Refused));
        Assert.That(sessions.Issued, Is.EqualTo(1));
    }

    [Test]
    public async Task FiveWrongCodes_ConsumeTheChallenge()
    {
        await Enrol();
        var token = await Challenge();

        for (var i = 0; i < settings.MaxAttemptsPerChallenge; i++)
            await Verify(token, "000000");
        var result = await Verify(token, CurrentCode());

        Assert.That(result.Status, Is.EqualTo(SignInStatus.Refused));
    }

    [Test]
    public async Task Delay_BlocksCodesButNotRecoveryCodes()
    {
        var codes = await Enrol();
        for (var i = 0; i < settings.FailuresBeforeDelay; i++)
            await Verify(await Challenge(), "000000");
        Assert.That((await Factor()).DelayUntil, Is.Not.Null);

        var blocked = await Verify(await Challenge(), CurrentCode());
        var recovered = await Verify(await Challenge(), codes[0], SecondFactorVerifier.RecoveryKind);

        Assert.That(blocked.Status, Is.EqualTo(SignInStatus.Refused));
        Assert.That(recovered.Status, Is.EqualTo(SignInStatus.SignedIn));
    }

    [Test]
    public async Task PasswordSignIn_DoesNotClearTheCounter()
    {
        await Enrol();
        await Verify(await Challenge(), "000000");

        await Challenge();

        Assert.That((await Factor()).FailedAttempts, Is.EqualTo(1));
    }

    [Test]
    public async Task UndecryptableSecret_RefusesCodeKeepsRecoveryAndChangesNothing()
    {
        var codes = await Enrol();
        protector.Broken = true;

        var refused = await Verify(await Challenge(), CurrentCode());
        var recovered = await Verify(await Challenge(), codes[0], SecondFactorVerifier.RecoveryKind);

        Assert.That(refused.Status, Is.EqualTo(SignInStatus.Refused));
        Assert.That(recovered.Status, Is.EqualTo(SignInStatus.SignedIn));
        Assert.That((await Factor()).FailedAttempts, Is.EqualTo(0));
        Assert.That(audit.Actions, Does.Contain("two-factor.secret-undecryptable"));
    }

    [Test]
    public async Task ResetRacingVerification_Wins()
    {
        await Enrol();
        var token = await Challenge();

        await Run(c => c.Reset.ResetAsync(userId, null, null, default));
        var result = await Verify(token, CurrentCode());

        Assert.That(result.Status, Is.EqualTo(SignInStatus.Refused));
        Assert.That(sessions.Revoked, Is.EqualTo(2));
    }

    [Test]
    public async Task SessionPortFailure_RefusesSignIn()
    {
        await Enrol();
        var token = await Challenge();
        sessions.Fail = true;

        var result = await Verify(token, CurrentCode());

        Assert.That(result.Status, Is.EqualTo(SignInStatus.Refused));
    }

    [Test]
    public async Task IssuingChallenge_DeletesExpiredAndUsedOnes()
    {
        await Enrol();
        await Verify(await Challenge(), CurrentCode());
        clock.Advance(TimeSpan.FromSeconds(30));

        await Challenge();

        await using var db = new ApplicationDbContext(options);
        Assert.That(await db.LoginChallenges.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task Confirm_RecordsStepAsAcceptedAndRevokesOtherTokens()
    {
        await Enrol();

        Assert.That((await Factor()).LastAcceptedTimeStep, Is.EqualTo(TotpAlgorithm.TimeStep(clock.GetUtcNow()) - 1));
        Assert.That(sessions.Revoked, Is.EqualTo(1));
    }

    [Test]
    public async Task Disable_NeedsAFreshCodeAndRevokesTokens()
    {
        await Enrol();
        Assert.That(await Run(c => c.Enrolment.DisableAsync(userId, "000000", "keep", default)), Is.False);
        Assert.That(await Run(c => c.Enrolment.DisableAsync(userId, CurrentCode(), "keep", default)), Is.True);

        await using var db = new ApplicationDbContext(options);
        Assert.That(await db.UserTwoFactors.CountAsync(), Is.EqualTo(0));
        Assert.That(sessions.Revoked, Is.EqualTo(2));
        Assert.That(sessions.Kept, Is.EqualTo("keep"));
    }

    [Test]
    public async Task AdministratorReset_NeedsOwnCodeAndNeverOwnAccount()
    {
        await Enrol();
        var admin = await AddUser("admin");
        await Enrol(admin);

        Assert.That(await Run(c => c.Reset.ResetAsync(admin, admin, CurrentCode(adminSecret), default)), Is.False);
        Assert.That(await Run(c => c.Reset.ResetAsync(userId, admin, "000000", default)), Is.False);
        Assert.That(await Run(c => c.Reset.ResetAsync(userId, admin, CurrentCode(adminSecret), default)), Is.True);
    }

    private byte[] adminSecret = null!;

    private async Task<Guid> AddUser(string name)
    {
        var id = Guid.NewGuid();
        await using var db = new ApplicationDbContext(options);
        db.Users.Add(new ApplicationUser { Id = id, UserName = name, Email = $"{name}@example.com", PublicUsername = name });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<string[]> Enrol(Guid? forUser = null)
    {
        var id = forUser ?? userId;
        var start = await Run(c => c.Enrolment.StartAsync(id, "who", default));
        var key = TotpAlgorithm.Base32Decode(start!.Secret);
        if (forUser is null) secret = key; else adminSecret = key;
        var codes = await Run(c => c.Enrolment.ConfirmAsync(id, CurrentCode(key), "keep", default));
        Assert.That(codes, Is.Not.Null);
        clock.Advance(TimeSpan.FromSeconds(TotpAlgorithm.StepSeconds));
        return codes!;
    }

    private string CurrentCode(byte[]? key = null) => TotpAlgorithm.Code(key ?? secret, TotpAlgorithm.TimeStep(clock.GetUtcNow()));

    private string CodeAtOffset(int steps) => TotpAlgorithm.Code(secret, TotpAlgorithm.TimeStep(clock.GetUtcNow()) + steps);

    private async Task<string> Challenge()
    {
        var result = await Run(c => c.Verifier.BeginSignInAsync(userId, SignInOrigin.Password, default));
        Assert.That(result.Status, Is.EqualTo(SignInStatus.Challenge));
        return result.ChallengeToken!;
    }

    private Task<SignInResult> Verify(string token, string code, string kind = SecondFactorVerifier.TotpKind)
        => Run(c => c.Verifier.VerifyAsync(token, kind, code, default));

    private async Task<UserTwoFactor> Factor()
    {
        await using var db = new ApplicationDbContext(options);
        return await db.UserTwoFactors.AsNoTracking().SingleAsync(t => t.UserId == userId);
    }

    private async Task<T> Run<T>(Func<Core, Task<T>> action)
    {
        await using var db = new ApplicationDbContext(options);
        var challenges = new LoginChallenges(db, clock, settings);
        return await action(new Core(
            new SecondFactorVerifier(db, challenges, sessions, audit, protector, clock, settings),
            new TwoFactorEnrolment(db, sessions, audit, protector, clock, settings),
            new TwoFactorReset(db, sessions, audit, protector, clock, settings)));
    }

    private sealed record Core(SecondFactorVerifier Verifier, TwoFactorEnrolment Enrolment, TwoFactorReset Reset);

    private sealed class TestClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }

    private sealed class FakeSessions : ISessionIssuer
    {
        public int Issued { get; private set; }
        public int Revoked { get; private set; }
        public string? Kept { get; private set; }
        public bool Fail { get; set; }

        public Task<SessionGrant> IssueAsync(Guid userId, SignInOrigin origin, CancellationToken cancellationToken)
        {
            if (Fail) throw new InvalidOperationException("down");
            Issued++;
            return Task.FromResult(new SessionGrant("access", "refresh", DateTime.UtcNow));
        }

        public Task RevokeRefreshTokensAsync(Guid userId, string? keepRefreshToken, CancellationToken cancellationToken)
        {
            Revoked++;
            Kept = keepRefreshToken;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeAudit : ITwoFactorAudit
    {
        public List<string> Actions { get; } = [];

        public Task RecordAsync(string action, Guid userId, Guid? actorId, CancellationToken cancellationToken)
        {
            Actions.Add(action);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeProtector : ITwoFactorSecretProtector
    {
        public bool Broken { get; set; }
        public string Protect(string plainText) => "p:" + plainText;

        public string Unprotect(string protectedText)
            => Broken ? throw new InvalidOperationException("keys lost") : protectedText["p:".Length..];
    }
}
