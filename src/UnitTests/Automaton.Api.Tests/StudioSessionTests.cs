using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using Automaton.Api.Application.Commands;
using Automaton.Api.Application.Commands.Handlers;
using Automaton.Api.Application.Queries;
using Automaton.Api.Application.Queries.Handlers;
using Automaton.Api.Authentication;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Extensions;
using Automaton.Api.Services;
using Automaton.Tests.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class StudioSessionTests
{
    [Test]
    public async Task ASignIn_KeepsItsIdThroughRenewals_AndEveryAccessTokenNamesIt()
    {
        await using var db = InMemory(Guid.NewGuid().ToString("N"));
        var user = await AddUserAsync(db);
        var (login, renew) = Services(db);

        var signedIn = await login.IssueForUserAsync(user, SignInOrigin.Password, 4, default);
        var id = (await db.RefreshTokens.SingleAsync()).SessionId;
        var renewed = await renew.Handle(new RefreshAccessTokenQuery(4, signedIn.RefreshToken), default);
        var again = await renew.Handle(new RefreshAccessTokenQuery(4, renewed.RefreshToken), default);

        Assert.That(id, Is.Not.Null);
        Assert.That((await db.RefreshTokens.SingleAsync()).SessionId, Is.EqualTo(id));
        foreach (var token in new[] { signedIn, renewed, again })
            Assert.That(new JwtSecurityTokenHandler().ReadJwtToken(token.AccessToken).Claims.Single(claim => claim.Type == StudioSession.ClaimType).Value, Is.EqualTo(id!.Value.ToString("N")));
        Assert.ThrowsAsync<RefreshTokenReplacedException>(() => renew.Handle(new RefreshAccessTokenQuery(4, signedIn.RefreshToken), default));
        Assert.That(await StudioSession.IsAliveAsync(db, id!.Value, user.Id, default), Is.True);
        Assert.That(await StudioSession.IsAliveAsync(db, id.Value, Guid.NewGuid(), default), Is.False);
    }

    [Test]
    public async Task AnInterruptedTwoFactorChange_StillEndsTheOtherSignIns()
    {
        await using var db = InMemory(Guid.NewGuid().ToString("N"));
        var user = await AddUserAsync(db);
        var kept = new RefreshToken(user.Id, SignInOrigin.Password);
        db.RefreshTokens.AddRange(kept, new RefreshToken(user.Id, SignInOrigin.Password));
        await db.SaveChangesAsync();

        await new AuthTokenSessionIssuer(null!, null!, null!, db, null!).RevokeRefreshTokensAsync(user.Id, kept.Token, new CancellationToken(true));

        Assert.That((await db.RefreshTokens.SingleAsync(token => token.RevokedAt == null)).Id, Is.EqualTo(kept.Id));
    }

    [TestCase("reset")]
    [TestCase("sign-out")]
    public async Task EndingASignIn_WhileItIsRenewed_LeavesNoneAlive_WhoeverIsFirst(string how)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        ApplicationDbContext Open(Func<Task>? beforeSave = null) => new(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(database.ConnectionString).AddInterceptors(new BeforeFirstSave(beforeSave)).Options);
        await using var setup = Open();
        var user = await AddUserAsync(setup);
        async Task<string> SignInAsync() { await using var db = Open(); return (await Services(db).Login.IssueForUserAsync(user, SignInOrigin.Password, 4, default)).RefreshToken; }
        Task RenewAsync(ApplicationDbContext db, string token) => Services(db).Renew.Handle(new RefreshAccessTokenQuery(4, token), default);
        Task EndAsync(ApplicationDbContext db, string token) => how == "reset"
            ? new UsersService(null!, null!, db, null!, null!, null!).RevokeAllRefreshTokensAsync(user.Id)
            : new RevokeRefreshTokenCommandHandler(db, NullLogger<RevokeRefreshTokenCommandHandler>.Instance).Handle(new RevokeRefreshTokenCommand(Guid.Empty, token), default);
        async Task<int> AliveAsync() { await using var db = Open(); return await db.RefreshTokens.CountAsync(token => token.RevokedAt == null); }

        var first = await SignInAsync();
        await using (var renewing = Open(async () => { await using var other = Open(); await EndAsync(other, first); }))
            Assert.ThrowsAsync<RefreshTokenReplacedException>(() => RenewAsync(renewing, first));
        Assert.That(await AliveAsync(), Is.Zero, "ended after the renewal read the token");

        var second = await SignInAsync();
        await using (var ending = Open(async () => { await using var other = Open(); await RenewAsync(other, second); }))
            await EndAsync(ending, second);
        Assert.That(await AliveAsync(), Is.Zero, "renewed after the ending read the token");
    }

    [Test]
    public async Task AnAccessToken_StopsWithItsSignIn_AndOneThatNamesNoneWithItsPerson()
    {
        var name = Guid.NewGuid().ToString("N");
        await using var db = InMemory(name);
        var user = await AddUserAsync(db);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(Jwt);
        builder.Services.AddScoped(_ => InMemory(name));
        builder.Services.AddJwtAuthentication(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AuthenticationSettings:HMacSettings:SecretKey"] = Key, ["JwtOptions:ValidateIssuer"] = "false", ["JwtOptions:ValidateAudience"] = "false"
        }).Build());
        builder.Services.AddAuthorization();
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/me", () => "ok").RequireAuthorization();
        await app.StartAsync();
        async Task<HttpStatusCode> CallAsync(string token)
        {
            using var client = app.GetTestClient();
            client.DefaultRequestHeaders.Authorization = new("Bearer", token);
            return (await client.GetAsync("/me")).StatusCode;
        }

        var signedIn = (await Services(db).Login.IssueForUserAsync(user, SignInOrigin.Password, 4, default)).AccessToken;
        var unnamed = new JwtService(Jwt, NullLogger<JwtService>.Instance).GenerateToken(user.Id.ToString(), user.Email!).AccessToken;
        Assert.That(await CallAsync(signedIn), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await CallAsync(unnamed), Is.EqualTo(HttpStatusCode.OK));

        await StudioSession.EndAsync(db, token => token.UserId == user.Id, default);
        Assert.That(await CallAsync(signedIn), Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(await CallAsync(unnamed), Is.EqualTo(HttpStatusCode.OK));

        user.LockoutEnd = DateTimeOffset.MaxValue;
        await db.SaveChangesAsync();
        Assert.That(await CallAsync(unnamed), Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task ACookieSignIn_StopsWhenItsPersonIsDisabled()
    {
        var name = Guid.NewGuid().ToString("N");
        await using var db = InMemory(name);
        var user = await AddUserAsync(db);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddScoped(_ => InMemory(name));
        builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme).AddCookie(IdentityConstants.ApplicationScheme);
        builder.Services.AddApiCookieAuthentication();
        builder.Services.AddAuthorization();
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/sign-in", (HttpContext context) => context.SignInAsync(IdentityConstants.ApplicationScheme,
            new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id.ToString())], "test"))));
        app.MapGet("/api/me", () => "ok").RequireAuthorization();
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("Cookie", (await client.GetAsync("/sign-in")).Headers.GetValues("Set-Cookie").Single().Split(';')[0]);

        Assert.That((await client.GetAsync("/api/me")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        user.LockoutEnd = DateTimeOffset.MaxValue;
        await db.SaveChangesAsync();
        Assert.That((await client.GetAsync("/api/me")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    private static readonly string Key = new('k', 64);
    private static readonly JwtOptions Jwt = new()
    {
        ValidateIssuer = false, ValidateAudience = false,
        SigningCredentials = new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256)
    };

    private static ApplicationDbContext InMemory(string name) => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(name).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);

    private static async Task<ApplicationUser> AddUserAsync(ApplicationDbContext db)
    {
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = "a@example.com", NormalizedUserName = "A@EXAMPLE.COM", Email = "a@example.com", Name = "A", PublicUsername = "a", SecurityStamp = "s" };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    private static (AuthTokenService Login, RefreshAccessTokenQueryHandler Renew) Services(ApplicationDbContext db)
    {
        var manager = new UserManager<ApplicationUser>(
            new UserStore<ApplicationUser, ApplicationRole, ApplicationDbContext, Guid, IdentityUserClaim<Guid>, ApplicationUserRole,
                IdentityUserLogin<Guid>, IdentityUserToken<Guid>, IdentityRoleClaim<Guid>>(db),
            null!, null!, [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!, NullLogger<UserManager<ApplicationUser>>.Instance);
        var users = new UsersService(manager, null!, db, null!, null!, null!);
        var jwt = new JwtService(Jwt, NullLogger<JwtService>.Instance);
        return (new AuthTokenService(db, jwt, users), new RefreshAccessTokenQueryHandler(db, jwt, users, NullLogger<RefreshAccessTokenQueryHandler>.Instance));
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
