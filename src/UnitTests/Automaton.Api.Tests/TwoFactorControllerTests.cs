using System.Text.Json;
using Automaton.Api.Controllers;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Api.Services.Interfaces;
using Automaton.Identity.TwoFactor;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class TwoFactorControllerTests
{
    private SqliteConnection connection = null!;
    private DbContextOptions<ApplicationDbContext> options = null!;
    private Clock clock = null!;
    private RecordingAudit audit = null!;
    private TwoFactorUserRateLimiter limiter = null!;
    private readonly EphemeralDataProtectionProvider keys = new();
    private Guid userId;
    private byte[] secret = null!;
    private string[] recoveryCodes = null!;
    private string enrolmentSecret = null!;

    [SetUp]
    public async Task SetUp()
    {
        connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using (var db = new ApplicationDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            userId = Guid.NewGuid();
            db.Users.Add(new ApplicationUser { Id = userId, UserName = "u", Email = "u@example.com", PublicUsername = "u" });
            await db.SaveChangesAsync();
        }

        clock = new Clock(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        audit = new RecordingAudit();
        limiter = new TwoFactorUserRateLimiter(clock);
        await Enrol();
    }

    [TearDown]
    public async Task TearDown() => await connection.DisposeAsync();

    [Test]
    public async Task Verify_RightCode_ReturnsSignedInAndCookie()
    {
        var challenge = await Challenge();
        var (result, response) = await Post(c => c.Verify(new TwoFactorChallengeRequest { Challenge = challenge, Kind = "totp", Code = Code() }, default));

        var body = (LoginResponse)((OkObjectResult)result.Result!).Value!;
        Assert.That(body.Status, Is.EqualTo("signedIn"));
        Assert.That(body.AccessToken, Is.EqualTo("access"));
        Assert.That(body.UserId, Is.EqualTo(userId.ToString()));
        Assert.That(response.Headers.SetCookie.ToString(), Does.Contain("refresh"));
    }

    [Test]
    public async Task Verify_WrongCode_Returns401CodeNotAccepted()
    {
        var challenge = await Challenge();
        var (result, response) = await Post(c => c.Verify(new TwoFactorChallengeRequest { Challenge = challenge, Kind = "totp", Code = "000000" }, default));

        Assert.That(((UnauthorizedObjectResult)result.Result!).Value!.ToString(), Does.Contain("Code not accepted."));
        Assert.That(response.Headers.SetCookie.ToString(), Is.Empty);
        Assert.That(audit.Requests.Select(r => r.EventType), Does.Contain("TwoFactorFailed"));
    }

    [Test]
    public async Task Verify_ExpiredChallenge_Returns401()
    {
        var challenge = await Challenge();
        clock.Advance(TimeSpan.FromMinutes(6));
        var (result, _) = await Post(c => c.Verify(new TwoFactorChallengeRequest { Challenge = challenge, Kind = "totp", Code = Code() }, default));

        Assert.That(result.Result, Is.InstanceOf<UnauthorizedObjectResult>());
    }

    [Test]
    public async Task Verify_RecoveryCode_WorksOnce()
    {
        var first = await Challenge();
        var (ok, _) = await Post(c => c.Verify(new TwoFactorChallengeRequest { Challenge = first, Kind = "recoverycode", Code = recoveryCodes[0] }, default));
        var second = await Challenge();
        var (again, _) = await Post(c => c.Verify(new TwoFactorChallengeRequest { Challenge = second, Kind = "recoverycode", Code = recoveryCodes[0] }, default));

        Assert.That(ok.Result, Is.InstanceOf<OkObjectResult>());
        Assert.That(again.Result, Is.InstanceOf<UnauthorizedObjectResult>());
        Assert.That(audit.Requests.Select(r => r.EventType), Does.Contain("RecoveryCodeUsed"));
    }

    [Test]
    public async Task Verify_TooManyAttemptsForOneUser_Returns429()
    {
        ActionResult<LoginResponse>? last = null;
        for (var i = 0; i < 11; i++)
            last = (await Post(async c => await c.Verify(new TwoFactorChallengeRequest { Challenge = await Challenge(), Kind = "totp", Code = "000000" }, default))).Result;

        Assert.That(((ObjectResult)last!.Result!).StatusCode, Is.EqualTo(429));
    }

    [Test]
    public async Task Disable_WrongCode_Returns400_RightCodeTurnsItOff()
    {
        var (wrong, _) = await PostAction(c => c.Disable(new TwoFactorCodeRequest { Code = "000000" }, default));
        clock.Advance(TimeSpan.FromSeconds(TotpAlgorithm.StepSeconds));
        var (right, _) = await PostAction(c => c.Disable(new TwoFactorCodeRequest { Code = Code() }, default));

        Assert.That(wrong, Is.InstanceOf<BadRequestObjectResult>());
        Assert.That(right, Is.InstanceOf<NoContentResult>());
        await using var db = new ApplicationDbContext(options);
        Assert.That(await db.UserTwoFactors.CountAsync(), Is.EqualTo(0));
    }

    [Test]
    public async Task Regenerate_RightCode_ReturnsNewCodes()
    {
        clock.Advance(TimeSpan.FromSeconds(TotpAlgorithm.StepSeconds));
        var (result, _) = await PostAction(c => c.RegenerateRecoveryCodes(new TwoFactorCodeRequest { Code = Code() }, default));

        var body = (TwoFactorRecoveryCodesResponse)((OkObjectResult)((ActionResult<TwoFactorRecoveryCodesResponse>)result).Result!).Value!;
        Assert.That(body.RecoveryCodes, Has.Length.EqualTo(10));
    }

    [Test]
    public async Task StartEnrolment_WhenAlreadyOn_Returns409()
    {
        var (result, _) = await PostAction(c => c.StartEnrolment(default));

        Assert.That(((ActionResult<TwoFactorEnrolmentStartResponse>)result).Result, Is.InstanceOf<ConflictObjectResult>());
    }

    [Test]
    public async Task Status_WhenOn_ReportsEnabled()
    {
        var (result, _) = await PostAction(c => c.Status(default));

        var body = (TwoFactorStatusResponse)((OkObjectResult)((ActionResult<TwoFactorStatusResponse>)result).Result!).Value!;
        Assert.That(body.Enabled, Is.True);
    }

    [Test]
    public async Task NothingSecretReachesTheAuditTrail()
    {
        var challenge = await Challenge();
        await Post(c => c.Verify(new TwoFactorChallengeRequest { Challenge = challenge, Kind = "totp", Code = "000000" }, default));
        var again = await Challenge();
        await Post(c => c.Verify(new TwoFactorChallengeRequest { Challenge = again, Kind = "recoverycode", Code = recoveryCodes[1] }, default));
        clock.Advance(TimeSpan.FromSeconds(TotpAlgorithm.StepSeconds));
        await PostAction(c => c.Disable(new TwoFactorCodeRequest { Code = Code() }, default));

        var trail = JsonSerializer.Serialize(audit.Requests);
        Assert.That(audit.Requests, Is.Not.Empty);
        Assert.That(audit.Requests.All(r => r.Metadata is null), Is.True);
        foreach (var secretValue in new[] { enrolmentSecret, challenge, again, recoveryCodes[1], "000000" }.Concat(recoveryCodes))
            Assert.That(trail, Does.Not.Contain(secretValue));
    }

    [Test]
    public void TwoFactorCode_DoesNotLog()
    {
        var folders = new[] { "Automaton.Identity/TwoFactor", "Automaton.Api/Services/TwoFactor", "Automaton.Api/Controllers" };
        var root = FindSource();
        var files = new[] { folders[0], folders[1] }.SelectMany(f => Directory.GetFiles(Path.Combine(root, f), "*.cs"))
            .Append(Path.Combine(root, folders[2], "TwoFactorController.cs"));
        foreach (var file in files)
            Assert.That(File.ReadAllText(file), Does.Not.Contain("ILogger").And.Not.Contain("Console.Write").And.Not.Contain("Log."), file);
    }

    private static string FindSource()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Automaton.Identity")))
            dir = dir.Parent;
        return Path.Combine(dir!.FullName, "src");
    }

    private string Code() => TotpAlgorithm.Code(secret, TotpAlgorithm.TimeStep(clock.GetUtcNow()));

    private async Task Enrol()
    {
        var (started, _) = await PostAction(c => c.StartEnrolment(default));
        var start = ((ActionResult<TwoFactorEnrolmentStartResponse>)started).Result as OkObjectResult;
        enrolmentSecret = ((TwoFactorEnrolmentStartResponse)start!.Value!).Secret;
        secret = TotpAlgorithm.Base32Decode(enrolmentSecret);
        var (confirmed, _) = await PostAction(c => c.ConfirmEnrolment(new TwoFactorCodeRequest { Code = Code() }, default));
        recoveryCodes = ((TwoFactorRecoveryCodesResponse)((OkObjectResult)((ActionResult<TwoFactorRecoveryCodesResponse>)confirmed).Result!).Value!).RecoveryCodes;
        clock.Advance(TimeSpan.FromSeconds(TotpAlgorithm.StepSeconds));
    }

    private async Task<string> Challenge()
    {
        await using var db = new ApplicationDbContext(options);
        var verifier = Build(db, out _);
        return (await verifier.BeginSignInAsync(userId, SignInOrigin.Password, default)).ChallengeToken!;
    }

    private SecondFactorVerifier Build(ApplicationDbContext db, out TwoFactorController controller)
    {
        var settings = new TwoFactorOptions();
        var sessions = new Sessions();
        var protector = new TwoFactorSecretProtector(keys);
        var challenges = new LoginChallenges(db, clock, settings);
        var verifier = new SecondFactorVerifier(db, challenges, sessions, new TwoFactorAuditAdapter(audit), protector, clock, settings);
        var configuration = new ConfigurationService(new ConfigurationBuilder().Build());
        controller = new TwoFactorController(verifier, challenges,
            new TwoFactorEnrolment(db, sessions, new TwoFactorAuditAdapter(audit), protector, clock, settings), limiter, configuration)
        {
            ControllerContext = new ControllerContext { HttpContext = SignedInContext() }
        };
        return verifier;
    }

    private DefaultHttpContext SignedInContext()
    {
        var identity = new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, userId.ToString())], "test");
        return new DefaultHttpContext { User = new System.Security.Claims.ClaimsPrincipal(identity) };
    }

    private async Task<(T Result, HttpResponse Response)> Post<T>(Func<TwoFactorController, Task<T>> action)
    {
        await using var db = new ApplicationDbContext(options);
        Build(db, out var controller);
        return (await action(controller), controller.Response);
    }

    private async Task<(object Result, HttpResponse Response)> PostAction<T>(Func<TwoFactorController, Task<T>> action)
    {
        var (result, response) = await Post(action);
        return (result!, response);
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }

    private sealed class Sessions : ISessionIssuer
    {
        public Task<SessionGrant> IssueAsync(Guid userId, SignInOrigin origin, CancellationToken cancellationToken)
            => Task.FromResult(new SessionGrant("access", "refresh", DateTime.UtcNow.AddMinutes(10), userId));

        public Task RevokeRefreshTokensAsync(Guid userId, string? keepRefreshToken, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RecordingAudit : IAuditEventService
    {
        public List<Automaton.Api.Models.AuditEventWriteRequest> Requests { get; } = [];

        public Task WriteAsync(Automaton.Api.Models.AuditEventWriteRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.CompletedTask;
        }

        public Task WriteAsync(string action, string entityType, Guid? entityId, string message, object? metadata = null,
            string outcome = "Success", bool failOnError = false, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
