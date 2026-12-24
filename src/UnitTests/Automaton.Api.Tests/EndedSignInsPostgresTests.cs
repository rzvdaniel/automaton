using System.Security.Authentication;
using System.Text;
using Automaton.Api.Application.Queries;
using Automaton.Api.Application.Queries.Handlers;
using Automaton.Api.Authentication;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Api.Services.Interfaces;
using Automaton.Identity.TwoFactor;
using Automaton.Tests.Shared;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;

namespace Automaton.Api.Tests;

/// <summary>A login that was started before a password reset or change, or before the person was disabled, gives no sign-in.</summary>
[TestFixture]
public sealed class EndedSignInsPostgresTests
{
    private const string Email = "a@example.com";
    private const string Password = "Old-password-1";
    private PostgresTestDatabase database = null!;
    private Guid userId;

    [SetUp]
    public async Task SetUp()
    {
        database = await PostgresTestDatabase.CreateAsync();
        await using var services = Services();
        var user = new ApplicationUser { UserName = Email, Email = Email, Name = "A", PublicUsername = "a", EmailConfirmed = true, LockoutEnabled = true };
        var created = await services.GetRequiredService<UserManager<ApplicationUser>>().CreateAsync(user, Password);
        Assert.That(created.Succeeded, Is.True);
        userId = user.Id;
    }

    [TearDown]
    public async Task TearDown() { if (database is not null) await database.DisposeAsync(); }

    [TestCase("reset")]
    [TestCase("change")]
    [TestCase("disable")]
    public async Task AnOpenSecondStep_IsRefusedAfterwards(string how)
    {
        var codes = await EnrolAsync();
        Assert.That(await LoginAsync(codes[0]), Is.True, "the second step works before");
        await using var services = Services();
        var open = await services.GetRequiredService<PasswordSignInService>().SignInAsync(Email, Password, default);

        await EndAsync(how);

        Assert.That((await SecondStepAsync(open.ChallengeToken!, codes[1])).Status, Is.EqualTo(SignInStatus.Refused));
        Assert.That(await AliveAsync(), Is.Zero);
    }

    [TestCase("reset", false)]
    [TestCase("reset", true)]
    [TestCase("change", false)]
    [TestCase("change", true)]
    [TestCase("disable", false)]
    [TestCase("disable", true)]
    public async Task AnEnd_BetweenThePasswordCheckAndTheAnswer_LeavesNoSignIn(string how, bool twoFactor)
    {
        var code = twoFactor ? (await EnrolAsync())[0] : null;

        var ended = false;
        Assert.That(await LoginAsync(code, async () => { await EndAsync(how); ended = true; }), Is.False);
        Assert.That(ended, Is.True);
        Assert.That(await AliveAsync(), Is.Zero);
    }

    [Test]
    public async Task DisablingBetweenThePasswordCheckAndTheQuestion_LeavesNoQuestionToAnswerLater()
    {
        await EnrolAsync();
        await using var services = Services(() => EndAsync("disable"));

        Assert.ThrowsAsync<InvalidCredentialsException>(() => services.GetRequiredService<PasswordSignInService>().SignInAsync(Email, Password, default));
    }

    [Test]
    public async Task ARenewal_IsRefusedForADisabledPerson_ButNotAfterWrongPasswords()
    {
        await using var services = Services();
        var token = (await services.GetRequiredService<PasswordSignInService>().SignInAsync(Email, Password, default)).Grant!.RefreshToken;

        await LockAsync(DateTimeOffset.UtcNow.AddMinutes(15));
        token = await RenewAsync(token);

        await LockAsync(DateTimeOffset.MaxValue);
        Assert.ThrowsAsync<AuthenticationException>(() => RenewAsync(token));
    }

    [Test]
    public async Task AnInterruptedDisable_StillEndsTheSignIns()
    {
        Assert.That(await LoginAsync(null), Is.True);
        await using var services = Services();

        await services.GetRequiredService<UsersService>().SetDisabledAsync(userId, true, new CancellationToken(true));

        Assert.That(await AliveAsync(), Is.Zero);
    }

    private async Task<bool> LoginAsync(string? code, Func<Task>? beforeFirstSave = null)
    {
        await using var services = Services(beforeFirstSave);
        try
        {
            var result = await services.GetRequiredService<PasswordSignInService>().SignInAsync(Email, Password, default);
            if (result.Status == SignInStatus.Challenge)
                result = await SecondStepAsync(result.ChallengeToken!, code!);
            return result.Status == SignInStatus.SignedIn;
        }
        catch (InvalidCredentialsException) { return false; }
    }

    // A request of its own, as in the browser: it must not see what the first step still has in memory.
    private async Task<Automaton.Identity.TwoFactor.SignInResult> SecondStepAsync(string challenge, string code)
    {
        await using var services = Services();
        return await services.GetRequiredService<SecondFactorVerifier>().VerifyAsync(challenge, SecondFactorVerifier.RecoveryKind, code, default);
    }

    private async Task<string[]> EnrolAsync()
    {
        await using var services = Services();
        var enrolment = services.GetRequiredService<TwoFactorEnrolment>();
        var start = await enrolment.StartAsync(userId, "who", default);
        var code = TotpAlgorithm.Code(TotpAlgorithm.Base32Decode(start!.Secret), TotpAlgorithm.TimeStep(DateTimeOffset.UtcNow));
        return (await enrolment.ConfirmAsync(userId, code, null, default))!;
    }

    private async Task EndAsync(string how)
    {
        await using var services = Services();
        var users = services.GetRequiredService<UsersService>();
        var manager = services.GetRequiredService<UserManager<ApplicationUser>>();
        if (how == "disable") { await users.SetDisabledAsync(userId, true); return; }
        if (how == "change") await users.UpdatePassword(userId, Password, "New-password-2");
        else await users.ResetPasswordAsync(userId, await manager.GeneratePasswordResetTokenAsync((await manager.FindByIdAsync(userId.ToString()))!), "New-password-2");
        await users.RevokeAllRefreshTokensAsync(userId);
    }

    private async Task LockAsync(DateTimeOffset until)
    {
        await using var services = Services();
        var manager = services.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.That((await manager.SetLockoutEndDateAsync((await manager.FindByIdAsync(userId.ToString()))!, until)).Succeeded, Is.True);
    }

    private async Task<string> RenewAsync(string token)
    {
        await using var services = Services();
        return (await services.GetRequiredService<RefreshAccessTokenQueryHandler>().Handle(new RefreshAccessTokenQuery(4, token), default)).RefreshToken;
    }

    private async Task<int> AliveAsync()
    {
        await using var db = database.Open();
        return await db.RefreshTokens.CountAsync(token => token.RevokedAt == null);
    }

    private ServiceProvider Services(Func<Task>? beforeFirstSave = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpContextAccessor();
        services.AddDbContext<ApplicationDbContext>(options => options.UseNpgsql(database.ConnectionString).AddInterceptors(new BeforeFirstSave(beforeFirstSave)), ServiceLifetime.Singleton);
        services.AddIdentity<ApplicationUser, ApplicationRole>().AddEntityFrameworkStores<ApplicationDbContext>().AddDefaultTokenProviders();
        services.AddSingleton(TimeProvider.System).AddSingleton(new TwoFactorOptions());
        services.AddSingleton<ITwoFactorAudit, NoAudit>().AddSingleton<IAuditEventService, NoAudit>();
        services.AddSingleton<ITwoFactorSecretProtector, PlainProtector>();
        services.AddSingleton(new ConfigurationService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["AppConfig:RefreshTokenLifetime"] = "4" }).Build()));
        services.AddSingleton<IJwtService>(new JwtService(new JwtOptions { SigningCredentials = new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(new string('k', 64))), SecurityAlgorithms.HmacSha256) }, NullLogger<JwtService>.Instance));
        services.AddScoped(provider => new UsersService(provider.GetRequiredService<UserManager<ApplicationUser>>(), provider.GetRequiredService<RoleManager<ApplicationRole>>(),
            provider.GetRequiredService<ApplicationDbContext>(), new UserContextService(new HttpContextAccessor { HttpContext = new DefaultHttpContext() }), provider.GetRequiredService<IAuditEventService>(), null!));
        services.AddScoped<AuthTokenService>().AddScoped<ISessionIssuer, AuthTokenSessionIssuer>().AddScoped<LoginChallenges>().AddScoped<SecondFactorVerifier>()
            .AddScoped<TwoFactorEnrolment>().AddScoped<PasswordSignInService>().AddScoped<RefreshAccessTokenQueryHandler>();
        return services.BuildServiceProvider();
    }

    private sealed class NoAudit : ITwoFactorAudit, IAuditEventService
    {
        public Task RecordAsync(string action, Guid userId, Guid? actorId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task WriteAsync(AuditEventWriteRequest request, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task WriteAsync( string action, string entityType, Guid? entityId, string message, object? metadata = null, string outcome = "Success", bool failOnError = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class PlainProtector : ITwoFactorSecretProtector
    {
        public string Protect(string plainText) => plainText;
        public string Unprotect(string protectedText) => protectedText;
    }

    private sealed class BeforeFirstSave(Func<Task>? action) : SaveChangesInterceptor
    {
        private Func<Task>? pending = action;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var run = pending;
            pending = null;
            if (run is not null) await run();
            return result;
        }
    }
}
