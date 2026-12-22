using System.IdentityModel.Tokens.Jwt;
using System.Text;
using Automaton.Api.Application.Commands;
using Automaton.Api.Application.Commands.Handlers;
using Automaton.Api.Application.Queries;
using Automaton.Api.Application.Queries.Handlers;
using Automaton.Api.Authentication;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Services;
using Automaton.Tests.Shared;
using Microsoft.AspNetCore.Identity;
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

        var signedIn = await login.IssueForUserAsync(user, 4, default);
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

    [TestCase("reset")]
    [TestCase("sign-out")]
    public async Task EndingASignIn_WhileItIsRenewed_LeavesNoneAlive_WhoeverIsFirst(string how)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        ApplicationDbContext Open(Func<Task>? beforeSave = null) => new(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(database.ConnectionString).AddInterceptors(new BeforeFirstSave(beforeSave)).Options);
        await using var setup = Open();
        var user = await AddUserAsync(setup);
        async Task<string> SignInAsync() { await using var db = Open(); return (await Services(db).Login.IssueForUserAsync(user, 4, default)).RefreshToken; }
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
        var jwt = new JwtService(new JwtOptions { SigningCredentials = new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(new string('k', 64))), SecurityAlgorithms.HmacSha256) }, NullLogger<JwtService>.Instance);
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
