using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Api.Services.Interfaces;
using Automaton.Tests.Shared;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class OrganizationInvitationPostgresTests
{
    private const string Saved = "kim@example.com";
    private PostgresTestDatabase database = null!;

    [SetUp]
    public async Task SetUp() => database = await PostgresTestDatabase.CreateAsync();

    [TearDown]
    public async Task TearDown() { if (database is not null) await database.DisposeAsync(); }

    [TestCase("\u212Aim@example.com")]
    [TestCase("KIM@example.com")]
    public async Task InvitationGoesToTheAddressOnTheAccount(string typed)
    {
        await using var db = database.Open();
        var owner = new ApplicationUser { UserName = "owner@example.org", Email = "owner@example.org", Name = "Owner", PublicUsername = "owner" };
        var invited = new ApplicationUser { UserName = Saved, Email = Saved, Name = "Kim", PublicUsername = "kim" };
        var users = Users(db);
        Assert.That((await users.CreateAsync(owner)).Succeeded && (await users.CreateAsync(invited)).Succeeded, Is.True);
        var organization = new Organization { Id = Guid.NewGuid(), Name = "Org", Slug = "org", OwnerId = owner.Id, CreatedAt = DateTime.UtcNow, IsActive = true };
        db.Organizations.Add(organization);
        db.OrganizationMembers.Add(new OrganizationMember
        {
            OrganizationId = organization.Id, UserId = owner.Id, Role = OrganizationRole.OrgAdmin, IsActive = true, JoinedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        var emails = new RecordingEmailService();

        await Organizations(db, users, emails, owner.Id).InviteMemberAsync(
            organization.Id, new InviteMemberRequest { Email = typed, Role = OrganizationRole.Developer });

        var email = emails.Sent.Single();
        Assert.That(email.Variables, Does.ContainKey("SetupPasswordUrl"));
        Assert.That(email.To.Single().Email, Is.EqualTo(Saved));
        Assert.That((await db.OrganizationInvitations.SingleAsync()).Email, Is.EqualTo(Saved));
    }

    private static UserManager<ApplicationUser> Users(ApplicationDbContext db)
    {
        var users = new UserManager<ApplicationUser>(
            new UserStore<ApplicationUser, ApplicationRole, ApplicationDbContext, Guid, IdentityUserClaim<Guid>, ApplicationUserRole,
                IdentityUserLogin<Guid>, IdentityUserToken<Guid>, IdentityRoleClaim<Guid>>(db),
            Options.Create(new IdentityOptions()), new PasswordHasher<ApplicationUser>(), [], [],
            new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!, NullLogger<UserManager<ApplicationUser>>.Instance);
        users.RegisterTokenProvider(TokenOptions.DefaultProvider, new DataProtectorTokenProvider<ApplicationUser>(
            new EphemeralDataProtectionProvider(), Options.Create(new DataProtectionTokenProviderOptions()),
            NullLogger<DataProtectorTokenProvider<ApplicationUser>>.Instance));
        return users;
    }

    private static OrganizationService Organizations(
        ApplicationDbContext db, UserManager<ApplicationUser> users, IEmailService emails, Guid callerId)
    {
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var context = new UserContextService(accessor);
        context.ImpersonateUser(callerId);
        var audit = new AuditEventService(db, context, accessor);
        var configuration = new ConfigurationService(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AppConfig:WebsiteUrl"] = "https://studio.example.com" }).Build());
        var notifications = new OrganizationInvitationNotificationService(
            db, emails, configuration, users, new UsersService(users, null!, db, context, audit, null!));
        return new OrganizationService(db, context, notifications, null!, audit);
    }

    private sealed class RecordingEmailService : IEmailService
    {
        public List<EmailData> Sent { get; } = [];

        public Task<bool> Send(EmailData emailDetails, CancellationToken cancellationToken)
        {
            Sent.Add(emailDetails);
            return Task.FromResult(true);
        }
    }
}
