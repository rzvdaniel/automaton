using System.IdentityModel.Tokens.Jwt;
using System.Text;
using Automaton.Api.Application.Queries;
using Automaton.Api.Application.Queries.Handlers;
using Automaton.Api.Authentication;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Services;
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
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = "a@example.com", NormalizedUserName = "A@EXAMPLE.COM", Email = "a@example.com", Name = "A", PublicUsername = "a", SecurityStamp = "s" };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var manager = new UserManager<ApplicationUser>(
            new UserStore<ApplicationUser, ApplicationRole, ApplicationDbContext, Guid, IdentityUserClaim<Guid>, ApplicationUserRole,
                IdentityUserLogin<Guid>, IdentityUserToken<Guid>, IdentityRoleClaim<Guid>>(db),
            null!, null!, [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!, NullLogger<UserManager<ApplicationUser>>.Instance);
        var users = new UsersService(manager, null!, db, null!, null!, null!);
        var jwt = new JwtService(new JwtOptions { SigningCredentials = new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(new string('k', 64))), SecurityAlgorithms.HmacSha256) }, NullLogger<JwtService>.Instance);
        var renew = new RefreshAccessTokenQueryHandler(db, jwt, users, NullLogger<RefreshAccessTokenQueryHandler>.Instance);

        var signedIn = await new AuthTokenService(db, jwt, users).IssueForUserAsync(user, 4, default);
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
}
