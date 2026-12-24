using System.Net;
using System.Security.Claims;
using Automaton.Api.Data;
using Automaton.Api.Logging;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class AuditEventServiceLoggingTests
{
    [Test]
    public async Task WriteAsync_Success_LogsInformationWithCategoryAuditAndRowFields()
    {
        using var dbContext = CreateDbContext();
        var sink = new CapturingSink();
        var service = CreateService(dbContext, sink);
        var entityId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();

        await service.WriteAsync(new AuditEventWriteRequest
        {
            Action = "Create",
            EntityType = "ApiKey",
            EntityId = entityId,
            Message = "Created key developer-key",
            Metadata = new { Safe = "visible" },
            Outcome = "Success",
            TargetUserId = targetUserId
        });

        Assert.That(await dbContext.AuditEvents.CountAsync(), Is.EqualTo(1));
        var logEvent = sink.Events.Single();
        Assert.That(logEvent.Level, Is.EqualTo(LogEventLevel.Information));
        Assert.That(logEvent.Properties["category"], Is.EqualTo(new ScalarValue(LogCategories.Audit)));
        Assert.That(logEvent.Properties["SourceContext"], Is.EqualTo(new ScalarValue(typeof(AuditEventService).FullName)));
        Assert.That(logEvent.Properties["AuditEventType"], Is.EqualTo(new ScalarValue("ApiKeyCreate")));
        Assert.That(logEvent.Properties["Action"], Is.EqualTo(new ScalarValue("Create")));
        Assert.That(logEvent.Properties["Outcome"], Is.EqualTo(new ScalarValue("Success")));
        Assert.That(logEvent.Properties["EntityType"], Is.EqualTo(new ScalarValue("ApiKey")));
        Assert.That(logEvent.Properties["EntityId"], Is.EqualTo(new ScalarValue(entityId)));
        Assert.That(logEvent.Properties["ActorUserId"], Is.EqualTo(new ScalarValue(dbContext.AuditEvents.Single().UserId)));
        Assert.That(dbContext.AuditEvents.Single().UserName, Is.EqualTo("admin@automaton.test"));
        Assert.That(logEvent.RenderMessage(), Does.Not.Contain("admin@automaton.test"));
        Assert.That(logEvent.Properties["TargetUserId"], Is.EqualTo(new ScalarValue(targetUserId)));
        Assert.That(logEvent.Properties["IpAddress"], Is.EqualTo(new ScalarValue("203.0.113.7")));
        Assert.That(logEvent.Properties["Message"], Is.EqualTo(new ScalarValue("Created key developer-key")));
        Assert.That(logEvent.Properties["MetadataJson"].ToString(), Does.Contain("visible"));
        Assert.That(logEvent.RenderMessage(), Does.StartWith("Audit "));
        Assert.That(logEvent.RenderMessage(), Does.Contain("ApiKeyCreate"));
    }

    [TestCase("Failed")]
    [TestCase("Denied")]
    [TestCase("failed")]
    public async Task WriteAsync_NonSuccessOutcome_LogsWarningWithCategoryAudit(string outcome)
    {
        using var dbContext = CreateDbContext();
        var sink = new CapturingSink();
        var service = CreateService(dbContext, sink);

        await service.WriteAsync(new AuditEventWriteRequest
        {
            Action = "Reprovision",
            EntityType = "HostedRunner",
            Message = "Hosted runner could not start",
            Outcome = outcome
        });

        Assert.That(await dbContext.AuditEvents.CountAsync(), Is.EqualTo(1));
        var logEvent = sink.Events.Single();
        Assert.That(logEvent.Level, Is.EqualTo(LogEventLevel.Warning));
        Assert.That(logEvent.Properties["category"], Is.EqualTo(new ScalarValue(LogCategories.Audit)));
        Assert.That(logEvent.RenderMessage(), Does.Contain("Hosted runner could not start"));
    }

    [Test]
    public async Task WriteAsync_WithSecretMetadata_LogsSanitizedMetadata()
    {
        using var dbContext = CreateDbContext();
        var sink = new CapturingSink();
        var service = CreateService(dbContext, sink);

        await service.WriteAsync(new AuditEventWriteRequest
        {
            Action = "Create",
            EntityType = "ApiKey",
            Message = "Created key developer-key",
            Metadata = new { apiKey = "super-secret-value", name = "visible" },
            Outcome = "Success"
        });

        var logEvent = sink.Events.Single();
        Assert.That(logEvent.Properties["MetadataJson"].ToString(), Does.Not.Contain("super-secret-value"));
        Assert.That(logEvent.Properties["MetadataJson"].ToString(), Does.Contain("[REDACTED]"));
        Assert.That(logEvent.Properties["MetadataJson"].ToString(), Does.Contain("visible"));
        Assert.That(logEvent.RenderMessage(), Does.Not.Contain("super-secret-value"));
    }

    private static ApplicationDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        return new ApplicationDbContext(options);
    }

    private static AuditEventService CreateService(ApplicationDbContext dbContext, CapturingSink sink)
    {
        var userId = Guid.NewGuid();
        var httpContext = new DefaultHttpContext();
        httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Name, "admin@automaton.test")
        ], "Test"));
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.7");
        var accessor = new HttpContextAccessor { HttpContext = httpContext };
        var logger = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(sink)
            .CreateLogger();

        return new AuditEventService(dbContext, new UserContextService(accessor), accessor, logger);
    }

    private sealed class CapturingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent)
        {
            Events.Add(logEvent);
        }
    }
}
