using System.Security.Claims;
using Automaton.Api.Controllers.Admin;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Extensions;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Identity.TwoFactor;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class TwoFactorResetEntryPointTests
{
    private SqliteConnection connection = null!;
    private ServiceProvider services = null!;
    private Sessions sessions = null!;
    private Audit audit = null!;
    private Guid targetId;
    private Guid adminId;
    private byte[] adminSecret = null!;
    private readonly FixedClock clock = new(new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero));

    [SetUp]
    public async Task SetUp()
    {
        connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        sessions = new Sessions();
        audit = new Audit();
        var collection = new ServiceCollection();
        collection.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(connection));
        collection.AddLogging();
        collection.AddIdentityCore<ApplicationUser>().AddEntityFrameworkStores<ApplicationDbContext>();
        collection.AddSingleton<TimeProvider>(clock);
        collection.AddSingleton(new TwoFactorOptions());
        collection.AddSingleton<ISessionIssuer>(sessions);
        collection.AddSingleton<ITwoFactorAudit>(audit);
        collection.AddSingleton<ITwoFactorSecretProtector, Protector>();
        collection.AddScoped<TwoFactorReset>();
        collection.AddScoped<TwoFactorSecretCheck>();
        collection.AddScoped<TwoFactorEnrolment>();
        services = collection.BuildServiceProvider();

        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureCreatedAsync();
        targetId = await AddUser("target");
        adminId = await AddUser("admin");
        await Enrol(targetId);
        adminSecret = await Enrol(adminId);
    }

    [TearDown]
    public async Task TearDown()
    {
        await services.DisposeAsync();
        await connection.DisposeAsync();
    }

    [Test]
    public async Task Admin_WithOwnCode_ResetsRevokesAndAudits()
    {
        var result = await Reset(targetId, adminId, AdminCode());

        Assert.That(result, Is.TypeOf<NoContentResult>());
        Assert.That(await TwoFactorRows(targetId), Is.EqualTo(0));
        Assert.That(await TwoFactorRows(adminId), Is.EqualTo(1));
        Assert.That(sessions.Revoked, Does.Contain(targetId));
        Assert.That(audit.Entries, Does.Contain(("two-factor.reset", targetId, (Guid?)adminId)));
    }

    [TestCase(UserRole.Administrator, false)]
    [TestCase(UserRole.SystemAdministrator, true)]
    public async Task OnlySystemAdministratorsResetASystemAdministrator(string callerRole, bool allowed)
    {
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var role = new ApplicationRole { Id = Guid.NewGuid(), Name = UserRole.SystemAdministrator, NormalizedName = "SYSADMIN" };
            db.Roles.Add(role);
            db.UserRoles.Add(new ApplicationUserRole { UserId = targetId, RoleId = role.Id });
            await db.SaveChangesAsync();
        }

        var result = await Reset(targetId, adminId, AdminCode(), callerRole);

        Assert.That((result as ObjectResult)?.StatusCode, Is.EqualTo(allowed ? null : StatusCodes.Status403Forbidden));
        Assert.That(await TwoFactorRows(targetId), Is.EqualTo(allowed ? 0 : 1));
    }

    [TestCase("two-factor.reset")]
    [TestCase("two-factor.disabled")]
    [TestCase("two-factor.enabled")]
    public async Task AnInterruptedChange_IsStillAudited(string action)
    {
        var person = action == "two-factor.enabled" ? await AddUser("new") : adminId;
        await using var scope = services.CreateAsyncScope();
        var enrolment = scope.ServiceProvider.GetRequiredService<TwoFactorEnrolment>();
        var started = action == "two-factor.enabled" ? await enrolment.StartAsync(person, "who", default) : null;
        using var request = new CancellationTokenSource();
        sessions.OnRevoke = request.Cancel;

        if (action == "two-factor.reset") await scope.ServiceProvider.GetRequiredService<TwoFactorReset>().ResetAsync(person, null, null, request.Token);
        else if (action == "two-factor.disabled") await enrolment.DisableAsync(person, AdminCode(), null, request.Token);
        else await enrolment.ConfirmAsync(person, TotpAlgorithm.Code(TotpAlgorithm.Base32Decode(started!.Secret), TotpAlgorithm.TimeStep(clock.GetUtcNow())), null, request.Token);

        Assert.That(request.IsCancellationRequested, Is.True);
        Assert.That(audit.Entries.Select(entry => (entry.Action, entry.UserId)), Does.Contain((action, person)));
    }

    [Test]
    public async Task Admin_WrongOwnCode_ChangesNothing()
    {
        var result = await Reset(targetId, adminId, "000000");

        Assert.That(result, Is.TypeOf<BadRequestObjectResult>());
        Assert.That(await TwoFactorRows(targetId), Is.EqualTo(1));
        Assert.That(sessions.Revoked, Is.Empty);
    }

    [Test]
    public async Task Admin_CannotResetOwnAccount()
    {
        var result = await Reset(adminId, adminId, AdminCode());

        Assert.That(result, Is.TypeOf<BadRequestObjectResult>());
        Assert.That(await TwoFactorRows(adminId), Is.EqualTo(1));
    }

    [Test]
    public async Task Host_ResetsByEmailWithoutACode()
    {
        var output = new StringWriter();

        var exit = await HostTwoFactorReset.RunAsync(services, "TARGET@example.com", output, default);

        Assert.That(exit, Is.EqualTo(0));
        Assert.That(output.ToString(), Does.Contain("target@example.com").IgnoreCase);
        Assert.That(await TwoFactorRows(targetId), Is.EqualTo(0));
        Assert.That(sessions.Revoked, Does.Contain(targetId));
        Assert.That(audit.Entries, Does.Contain(("two-factor.reset", targetId, (Guid?)null)));
    }

    [Test]
    public async Task Host_UnknownEmail_FailsAndChangesNothing()
    {
        var output = new StringWriter();

        var exit = await HostTwoFactorReset.RunAsync(services, "nobody@example.com", output, default);

        Assert.That(exit, Is.Not.EqualTo(0));
        Assert.That(output.ToString(), Does.Contain("No user"));
        Assert.That(await TwoFactorRows(targetId), Is.EqualTo(1));
    }

    [Test]
    public void Arguments_AreRecognisedOnlyForTheResetCommand()
    {
        Assert.That(HostTwoFactorReset.TryParse(["reset-two-factor", "a@b.c"], out var email), Is.True);
        Assert.That(email, Is.EqualTo("a@b.c"));
        Assert.That(HostTwoFactorReset.TryParse(["reset-two-factor"], out _), Is.True);
        Assert.That(HostTwoFactorReset.TryParse([], out _), Is.False);
        Assert.That(HostTwoFactorReset.TryParse(["--urls", "http://x"], out _), Is.False);
    }

    [Test]
    public void ProgramWithResetArguments_ReturnsBeforeMigrationsAndTheWebServer()
    {
        var program = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "Automaton.Api", "Program.cs"));
        var branch = program.IndexOf("HostTwoFactorReset.TryParse", StringComparison.Ordinal);

        Assert.That(branch, Is.GreaterThan(0));
        Assert.That(program.IndexOf("return await HostTwoFactorReset.RunAsync", StringComparison.Ordinal), Is.GreaterThan(branch));
        Assert.That(program.IndexOf("InitializeAutomatonApiAsync", StringComparison.Ordinal), Is.GreaterThan(branch));
        Assert.That(program.IndexOf("RunAsync()", StringComparison.Ordinal), Is.GreaterThan(branch));
    }

    [Test]
    public async Task SecretCheck_WithTheRightKeys_ReportsAllReadableAndPrintsCountsOnly()
    {
        var output = new StringWriter();

        var exit = await HostTwoFactorSecretCheck.RunAsync(services, output, default);

        Assert.That(exit, Is.EqualTo(0));
        Assert.That(output.ToString().Trim(), Is.EqualTo("two-factor secrets readable: 2 of 2"));
    }

    [Test]
    public async Task SecretCheck_WithDifferentKeys_FailsWithACountAndLeaksNothing()
    {
        Protector.Broken = true;
        try
        {
            var output = new StringWriter();

            var exit = await HostTwoFactorSecretCheck.RunAsync(services, output, default);

            Assert.That(exit, Is.EqualTo(1));
            var text = output.ToString().Trim();
            Assert.That(text, Is.EqualTo("two-factor secrets readable: 0 of 2"));
            Assert.That(text, Does.Not.Contain("p:").And.Not.Contain("example.com"));
        }
        finally
        {
            Protector.Broken = false;
        }
    }

    [Test]
    public async Task SecretCheck_WithNobodyEnrolled_PassesWithZeroOfZero()
    {
        await using (var scope = services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().UserTwoFactors.ExecuteDeleteAsync();
        var output = new StringWriter();

        var exit = await HostTwoFactorSecretCheck.RunAsync(services, output, default);

        Assert.That(exit, Is.EqualTo(0));
        Assert.That(output.ToString().Trim(), Is.EqualTo("two-factor secrets readable: 0 of 0"));
    }

    [Test]
    public void SecretCheckArguments_AreRecognisedAndHandledBeforeTheWebServer()
    {
        Assert.That(HostTwoFactorSecretCheck.TryParse(["check-two-factor-secrets"]), Is.True);
        Assert.That(HostTwoFactorSecretCheck.TryParse(["reset-two-factor"]), Is.False);
        var program = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "Automaton.Api", "Program.cs"));
        var branch = program.IndexOf("return await HostTwoFactorSecretCheck.RunAsync", StringComparison.Ordinal);
        Assert.That(branch, Is.GreaterThan(0));
        Assert.That(program.IndexOf("InitializeAutomatonApiAsync", StringComparison.Ordinal), Is.GreaterThan(branch));
    }

    private async Task<IActionResult> Reset(Guid target, Guid actor, string code, string role = UserRole.Administrator)
    {
        await using var scope = services.CreateAsyncScope();
        var users = new UsersService(scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(), null!,
            scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), null!, null!, null!);
        var controller = new AdminUsersController(null!, users, null!, null!, null!)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, actor.ToString()), new Claim(ClaimTypes.Role, role)], "test"))
                }
            }
        };
        return await controller.ResetTwoFactor(target, new TwoFactorCodeRequest { Code = code }, scope.ServiceProvider.GetRequiredService<TwoFactorReset>(), default);
    }

    private string AdminCode() => TotpAlgorithm.Code(adminSecret, TotpAlgorithm.TimeStep(clock.GetUtcNow()));

    private async Task<int> TwoFactorRows(Guid id)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().UserTwoFactors.CountAsync(t => t.UserId == id);
    }

    private async Task<Guid> AddUser(string name)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var id = Guid.NewGuid();
        db.Users.Add(new ApplicationUser
        {
            Id = id, UserName = name, NormalizedUserName = name.ToUpperInvariant(), Email = $"{name}@example.com",
            NormalizedEmail = $"{name}@example.com".ToUpperInvariant(), PublicUsername = name
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<byte[]> Enrol(Guid id)
    {
        await using var scope = services.CreateAsyncScope();
        var enrolment = scope.ServiceProvider.GetRequiredService<TwoFactorEnrolment>();
        var started = await enrolment.StartAsync(id, "who", default);
        var key = TotpAlgorithm.Base32Decode(started!.Secret);
        var codes = await enrolment.ConfirmAsync(id, TotpAlgorithm.Code(key, TotpAlgorithm.TimeStep(clock.GetUtcNow())), "keep", default);
        Assert.That(codes, Is.Not.Null);
        clock.Advance(TimeSpan.FromSeconds(TotpAlgorithm.StepSeconds));
        sessions.Revoked.Clear();
        audit.Entries.Clear();
        return key;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Automaton.All.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private sealed class FixedClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }

    private sealed class Sessions : ISessionIssuer
    {
        public List<Guid> Revoked { get; } = [];
        public Action? OnRevoke { get; set; }
        public Task<SessionGrant> IssueAsync(Guid userId, SignInOrigin origin, CancellationToken cancellationToken)
            => Task.FromResult(new SessionGrant("a", "r", DateTime.UtcNow));

        public Task RevokeRefreshTokensAsync(Guid userId, string? keepRefreshToken, CancellationToken cancellationToken)
        {
            Revoked.Add(userId);
            OnRevoke?.Invoke();
            return Task.CompletedTask;
        }
    }

    private sealed class Audit : ITwoFactorAudit
    {
        public List<(string Action, Guid UserId, Guid? ActorId)> Entries { get; } = [];

        public Task RecordAsync(string action, Guid userId, Guid? actorId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Entries.Add((action, userId, actorId));
            return Task.CompletedTask;
        }
    }

    private sealed class Protector : ITwoFactorSecretProtector
    {
        public static bool Broken { get; set; }
        public string Protect(string plainText) => "p:" + plainText;

        public string Unprotect(string protectedText)
            => Broken ? throw new InvalidOperationException("wrong key") : protectedText["p:".Length..];
    }
}
