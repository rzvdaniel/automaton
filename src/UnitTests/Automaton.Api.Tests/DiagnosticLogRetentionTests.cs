using System.Security.Claims;
using Automaton.Api.Extensions;
using Automaton.Api.Logging;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Serilog;

namespace Automaton.Api.Tests;

[TestFixture]
public class DiagnosticLogRetentionTests
{
    [Test]
    public void TheLogFileHidesPersonalDataAndNamesTheUserById()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"automaton-log-masking-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid().ToString();
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, userId), new Claim(ClaimTypes.Name, "ana@example.com")], "Test"))
            }
        };
        using var services = new ServiceCollection().AddSingleton(new RequestUserIdEnricher(accessor)).BuildServiceProvider();
        try
        {
            var configuration = ApiLoggerConfiguration.Create(new LoggerConfiguration(), services);
            ApiLoggerSinks.Configure(configuration, false, directory, 3, 1024 * 1024);
            using (var logger = configuration.CreateLogger())
            {
                logger.Warning("{ClientIP} limit for {Email}", "203.0.113.7", "bob@example.com");
            }

            var text = File.ReadAllText(Directory.GetFiles(directory).Single());
            Assert.That(text, Does.Contain("203.0.113.x limit for [email]").And.Contain(userId));
            Assert.That(text, Does.Not.Contain("example.com").And.Not.Contain("203.0.113.7"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [TestCase("/app-connections/id/secret-path", false)]
    [TestCase("/APP-connections/id/secret-path", false)]
    [TestCase("/api/apps/secret-path", true)]
    [TestCase("/app-connectionsfoo/secret-path", true)]
    public void TheLogFileNamesThePathOfARequestExceptBetweenApps(string path, bool named)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"automaton-log-paths-{Guid.NewGuid():N}");
        using var services = new ServiceCollection().AddSingleton(new RequestUserIdEnricher(new HttpContextAccessor())).BuildServiceProvider();
        try
        {
            var configuration = ApiLoggerConfiguration.Create(new LoggerConfiguration(), services);
            ApiLoggerSinks.Configure(configuration, false, directory, 3, 1024 * 1024);
            using (var provider = new Serilog.Extensions.Logging.SerilogLoggerProvider(configuration.CreateLogger(), dispose: true))
            {
                var logger = provider.CreateLogger("test");
                using (logger.BeginScope(new Dictionary<string, object> { ["RequestPath"] = path, ["RequestId"] = "request-7" }))
                    logger.Log(Microsoft.Extensions.Logging.LogLevel.Warning, default, "the app is away", null, (text, _) => text);
            }

            var text = File.ReadAllText(Directory.GetFiles(directory).Single());
            Assert.That(text, Does.Contain("the app is away").And.Contain("request-7"));
            Assert.That(text.Contains("secret-path"), Is.EqualTo(named));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public void DiagnosticLogsRollAtSizeAndRetainRecentFiles()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"automaton-log-retention-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var configuration = new LoggerConfiguration();
            ApiLoggerSinks.Configure(configuration, false, directory, 3, 256);
            using (var logger = configuration.CreateLogger())
            {
                for (var index = 0; index < 12; index++)
                {
                    logger.Information("Retention event {Index}: {Content}", index, new string('x', 128));
                }
            }

            var files = Directory.GetFiles(directory, "diagnostic-*.log");
            Assert.That(files.Length, Is.InRange(2, 3));
            Assert.That(files.Any(file => File.ReadAllText(file).Contains("Retention event 11:", StringComparison.Ordinal)), Is.True);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
