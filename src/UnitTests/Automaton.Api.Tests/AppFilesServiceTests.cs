using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Core.Models;
using Microsoft.AspNetCore.Http;

using static Automaton.Api.Tests.BackendRouteConfigTestFixture;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class AppFilesServiceTests
{
    private sealed class FakeRelay : IAppVolumeRelay
    {
        public byte[] Body { get; set; } = "hello"u8.ToArray();
        public List<(string Operation, string Path)> Calls { get; } = [];

        public Task<RunnerReply> SendAsync(
            Guid runnerId, Guid appId, Guid targetId, string volume, string operation, string path, long? max, CancellationToken token)
        {
            Calls.Add((operation, path));
            var content = operation == "list"
                ? JsonContent.Create(new { totalBytes = 2048, entries = new[] { new { name = "a.txt", kind = "file", size = 5, modified = DateTimeOffset.UnixEpoch } } })
                : (HttpContent)new ByteArrayContent(max is { } limit ? Body.Take((int)limit).ToArray() : Body);
            return Task.FromResult(new RunnerReply(new HttpResponseMessage(HttpStatusCode.OK) { Content = content },
                new TunnelLease(new HttpMessageInvoker(new HttpClientHandler()), () => { })));
        }
    }

    private sealed class RecordingAudit : Automaton.Api.Services.Interfaces.IAuditEventService
    {
        public List<AuditEventWriteRequest> Written { get; } = [];
        public Task WriteAsync(AuditEventWriteRequest request, CancellationToken cancellationToken = default)
        {
            Written.Add(request);
            return Task.CompletedTask;
        }

        public Task WriteAsync(string action, string entityType, Guid? entityId, string message, object? metadata = null,
            string outcome = "Success", bool failOnError = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed record Setup(ApplicationDbContext Db, Guid SourceId, Guid ToolId, Guid OwnerId, Guid AdminId, Guid StrangerId)
    {
        public FakeRelay Relay { get; } = new();
        public RecordingAudit Audit { get; } = new();
    }

    private static string ComposeJson(params string[] volumes) => ApplicationContractSerialization.Serialize(new ApplicationContract
    {
        Compose = new ApplicationComposeSpec
        {
            PublicService = "web",
            Services = [new() { Name = "web", Image = "x/y:1", Port = 8080 }],
            Volumes = [.. volumes]
        }
    });

    private static async Task<Setup> CreateAsync(bool grant, bool adminRole = true)
    {
        var db = CreateDbContext();
        var runnerId = Guid.NewGuid();
        var setup = new Setup(db, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        AddMachineRunner(db, runnerId);
        foreach (var (id, json, userId) in new[] { (setup.SourceId, ComposeJson("content"), setup.OwnerId), (setup.ToolId, ComposeJson("srv"), setup.AdminId) })
        {
            var target = AppDeploymentTarget.CreateDefault(id, runnerId);
            target.GenericRuntimeDeployed = true;
            AddApp(db, id, target, json);
            db.WebAppUsers.Add(new WebAppUser { WebAppId = id, UserId = userId });
        }
        if (adminRole)
        {
            var role = new ApplicationRole { Id = Guid.NewGuid(), Name = UserRole.Administrator };
            db.Roles.Add(role);
            db.UserRoles.Add(new ApplicationUserRole { UserId = setup.AdminId, RoleId = role.Id });
        }
        if (grant)
            db.AppDataGrants.Add(new AppDataGrant { Id = Guid.NewGuid(), SourceAppId = setup.SourceId, GranteeAppId = setup.ToolId, Volume = "content" });
        await db.SaveChangesAsync();
        return setup;
    }

    private static AppFilesService Service(Setup setup, Guid userId)
    {
        var user = new UserContextService(new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "Test"))
            }
        });
        return new AppFilesService(setup.Db, new ResourceAuthorizationService(setup.Db, user), user, setup.Relay,
            new RecentActivityService(setup.Db, user), setup.Audit);
    }

    private static async Task<int> StatusOf(Func<Task> action)
    {
        var exception = Assert.ThrowsAsync<AppFilesException>(() => action());
        return exception!.StatusCode;
    }

    [Test]
    public async Task Owner_ListsAndViews_WithoutAnAuditRecord()
    {
        var setup = await CreateAsync(grant: false);
        var service = Service(setup, setup.OwnerId);

        var listing = await service.ListAsync(setup.SourceId, null, "", default);
        var text = await service.ViewAsync(setup.SourceId, null, "a.txt", default);

        Assert.That(listing.Volume, Is.EqualTo("content"));
        Assert.That(listing.TotalBytes, Is.EqualTo(2048));
        Assert.That(listing.Entries.Single().Name, Is.EqualTo("a.txt"));
        Assert.That(text, Is.EqualTo("hello"));
        Assert.That(setup.Audit.Written, Is.Empty);
    }

    [TestCase("../x")]
    [TestCase("a/../../x")]
    [TestCase("/etc/passwd")]
    [TestCase("a\\b")]
    public async Task PathsThatLeaveTheVolume_AreRefusedBeforeTheRunnerIsAsked(string path)
    {
        var setup = await CreateAsync(grant: false);
        var service = Service(setup, setup.OwnerId);

        Assert.That(await StatusOf(() => service.ListAsync(setup.SourceId, null, path, default)), Is.EqualTo(400));
        Assert.That(await StatusOf(() => service.ViewAsync(setup.SourceId, null, path, default)), Is.EqualTo(400));
        Assert.That(await StatusOf(() => service.DownloadAsync(setup.SourceId, null, path, default)), Is.EqualTo(400));
        Assert.That(setup.Relay.Calls, Is.Empty);
    }

    [Test]
    public async Task ARunnerAnswerOf404_ForASymlinkOrMissingPath_IsA404()
    {
        var setup = await CreateAsync(grant: false);
        var relay = new NotFoundRelay();
        var user = new UserContextService(new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, setup.OwnerId.ToString())], "Test")) }
        });
        var service = new AppFilesService(setup.Db, new ResourceAuthorizationService(setup.Db, user), user, relay,
            new RecentActivityService(setup.Db, user), setup.Audit);

        Assert.That(await StatusOf(() => service.ViewAsync(setup.SourceId, null, "link-to-etc", default)), Is.EqualTo(404));
    }

    private sealed class NotFoundRelay : IAppVolumeRelay
    {
        public Task<RunnerReply> SendAsync(
            Guid runnerId, Guid appId, Guid targetId, string volume, string operation, string path, long? max, CancellationToken token)
            => Task.FromResult(new RunnerReply(new HttpResponseMessage(HttpStatusCode.NotFound),
                new TunnelLease(new HttpMessageInvoker(new HttpClientHandler()), () => { })));
    }

    [Test]
    public async Task View_RefusesAFileOverOneMegabyte_AndBinaryFiles()
    {
        var setup = await CreateAsync(grant: false);
        var service = Service(setup, setup.OwnerId);

        setup.Relay.Body = new byte[AppFilesService.ViewLimitBytes + 1].Select(_ => (byte)'a').ToArray();
        Assert.That(await StatusOf(() => service.ViewAsync(setup.SourceId, null, "big.log", default)), Is.EqualTo(413));

        setup.Relay.Body = new byte[AppFilesService.ViewLimitBytes].Select(_ => (byte)'a').ToArray();
        Assert.That((await service.ViewAsync(setup.SourceId, null, "ok.log", default)).Length, Is.EqualTo(AppFilesService.ViewLimitBytes));

        setup.Relay.Body = [1, 0, 2];
        Assert.That(await StatusOf(() => service.ViewAsync(setup.SourceId, null, "ghost.db", default)), Is.EqualTo(415));
    }

    [Test]
    public async Task AStrangerAndAnAdministratorWithoutAGrant_GetA404()
    {
        var setup = await CreateAsync(grant: false);

        foreach (var who in new[] { setup.StrangerId, setup.AdminId })
        {
            var service = Service(setup, who);
            Assert.That(await StatusOf(() => service.ListAsync(setup.SourceId, null, "", default)), Is.EqualTo(404));
            Assert.That(await StatusOf(() => service.DownloadAsync(setup.SourceId, null, "a.txt", default)), Is.EqualTo(404));
        }
        Assert.That(setup.Relay.Calls, Is.Empty);
    }

    [Test]
    public async Task AGrantHolderWhoIsNotAnAdministrator_GetsA404()
    {
        var setup = await CreateAsync(grant: true, adminRole: false);

        Assert.That(await StatusOf(() => Service(setup, setup.AdminId).ListAsync(setup.SourceId, null, "", default)), Is.EqualTo(404));
    }

    [Test]
    public async Task AnAdministratorWithAGrant_Lists_AndTheAccessIsRecordedWithThePathOnly()
    {
        var setup = await CreateAsync(grant: true);

        await Service(setup, setup.AdminId).ListAsync(setup.SourceId, null, "images", default);
        await Service(setup, setup.AdminId).ViewAsync(setup.SourceId, null, "images/a.txt", default);

        Assert.That(setup.Audit.Written, Has.Count.EqualTo(2));
        Assert.That(setup.Audit.Written[1].Message, Does.Contain("images/a.txt").And.Not.Contain("hello"));
        Assert.That(setup.Db.RecentActivities.Count(a => a.ActivityType == Automaton.Core.Enums.ActivityType.AppFilesAccessed), Is.EqualTo(2));
    }
}
