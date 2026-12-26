using System.Diagnostics;
using Automaton.Core.Logs;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Automaton.Core.Tests.Logs;

[TestFixture]
public sealed class PersonalDataTests
{
    [TestCase("User 'ana.pop+test@example.co.uk' was deleted", "User '[email]' was deleted")]
    [TestCase("{\"email\":\"ana\\u002Btest@example.com\"}", "{\"email\":\"[email]\"}")]
    [TestCase("/reset-password?email=ana%2Btest%40example.com&x=1", "/reset-password?email=[email]&x=1")]
    [TestCase("o'brien@example.com, x", "[email], x")]
    [TestCase("203.0.113.7 GET /", "203.0.113.x GET /")]
    [TestCase("from ::ffff:203.0.113.7.", "from ::ffff:203.0.113.x.")]
    [TestCase("[2001:db8:1:2::7]:443", "[2001:db8:1::x]:443")]
    [TestCase("2001:db8:1:2:3:4:5:6", "2001:db8:1::x")]
    [TestCase("from 2001:db8:1:2::7: refused", "from 2001:db8:1::x: refused")]
    [TestCase("ip:2001:db8:1:2::7", "ip:2001:db8:1::x")]
    [TestCase("client_203.0.113.7", "client_203.0.113.x")]
    [TestCase("q=%20203.0.113.7", "q=%20203.0.113.x")]
    public void HidesEmailsAndPublicAddresses(string text, string expected)
        => Assert.That(PersonalData.Mask(text), Is.EqualTo(expected));

    [TestCase("10.0.0.12 127.0.0.1 172.18.0.5 192.168.1.4 169.254.1.1 100.64.0.9 0.0.0.0")]
    [TestCase("::1 fe80::1 fd00::12 ::")]
    [TestCase("at 12:34:56 on 2026-12-24T12:34:56.789 version 1.2.3 vue@3.5.1 00:1a:2b:3c:4d:5e")]
    [TestCase("Automaton.Core::Logs 550e8400-e29b-41d4-a716-446655440000 root@localhost")]
    public void KeepsLocalAddressesTimesAndVersions(string text)
        => Assert.That(PersonalData.Mask(text), Is.EqualTo(text));

    [TestCase("a", "@")]
    [TestCase("a'", "@")]
    [TestCase("%41", "@")]
    [TestCase("a@", "")]
    [TestCase("a@b.", "")]
    [TestCase("a.", "@a")]
    [TestCase("1.", "")]
    [TestCase("1:", "")]
    [TestCase("a:", "")]
    public void LongTextFromAVisitorStaysFast(string part, string end)
    {
        PersonalData.Mask("warm@up.example");
        var text = string.Concat(Enumerable.Repeat(part, 100_000)) + end;
        var watch = Stopwatch.StartNew();
        PersonalData.Mask(text);
        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));
    }

    [Test]
    public void HidesThemInEveryPartOfALogEvent()
    {
        var sink = new CapturingSink();
        using var logger = new LoggerConfiguration().WriteTo.Masked(sinks => sinks.Sink(sink)).CreateLogger();

        logger.ForContext("Nested", new { People = new[] { "ana@example.com" }, By = new Dictionary<string, string> { ["bob@example.com"] = "203.0.113.7", ["eve@example.com"] = "x" } }, true)
            .Error(new InvalidOperationException("no mailbox ana@example.com"), "literal ana@example.com {Count} {Email}", 3, "ana@example.com");

        var written = sink.Events.Single();
        Assert.Multiple(() =>
        {
            Assert.That(written.RenderMessage(), Is.EqualTo("literal [email] 3 \"[email]\""));
            Assert.That(written.Properties["Count"], Is.EqualTo(new ScalarValue(3)));
            Assert.That(written.Properties["Nested"].ToString(), Does.Contain("[email]").And.Contain("203.0.113.x").And.Not.Contain("example.com"));
            Assert.That(written.Exception!.Message, Is.EqualTo("no mailbox [email]"));
            Assert.That(written.Exception.ToString(), Does.StartWith("System.InvalidOperationException: no mailbox [email]"));
        });
    }

    [Test]
    public void OnlyARealEntryStartsAtTheBeginningOfALineInTheFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"log-forging-{Guid.NewGuid():N}.log");
        try
        {
            using (var logger = new LoggerConfiguration().WriteTo.Masked(sinks => sinks.File(path, outputTemplate: "ENTRY {Message:lj}{NewLine}{Exception}")).CreateLogger())
            {
                foreach (var lineBreak in new[] { "\r\n", "\r", "\n", "\u0085", "\u2028", "\u2029" })
                {
                    var forged = $"a{lineBreak}FORGED one";
                    logger.ForContext("Nested", new { Inner = new[] { forged } }, true)
                        .Error(new InvalidOperationException($"bad{lineBreak}FORGED two"), "template {Name} " + forged.Replace("{", "{{"), forged);
                }
                logger.Information("control {Value}", "x\u0001y\ttab");
            }
            var lines = File.ReadAllLines(path, System.Text.Encoding.UTF8)
                .SelectMany(line => line.Split('\u0085', '\u2028', '\u2029'))
                .ToList();
            Assert.Multiple(() =>
            {
                Assert.That(lines.Where(line => line.Contains("FORGED")).Where(line => !line.StartsWith(' ')
                    && !line.StartsWith("ENTRY ") && !line.StartsWith("System.")), Is.Empty);
                Assert.That(lines.Where(line => line.StartsWith("FORGED")), Is.Empty);
                Assert.That(string.Join('\n', lines), Does.Contain("x\\u0001y\ttab"));
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase("a\n", "")]
    [TestCase("a\r\n", "")]
    [TestCase("a\u2028", "")]
    public void LongTextWithManyLineBreaksStaysFast(string part, string end)
    {
        var text = string.Concat(Enumerable.Repeat(part, 100_000)) + end;
        var watch = Stopwatch.StartNew();
        LogText.SingleEntry(text);
        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));
    }

    [Test]
    public void KeepsLevelLimitsTraceIdsAndExceptionsWithoutPersonalData()
    {
        var sink = new CapturingSink();
        using var logger = new LoggerConfiguration().WriteTo.Masked(sinks => sinks.Sink(sink, LogEventLevel.Warning)).CreateLogger();
        var error = new InvalidOperationException("plain");

        logger.Information("below the limit");
        logger.Warning(error, "no trace");
        using var activity = new Activity("test").SetIdFormat(ActivityIdFormat.W3C).Start();
        logger.Warning("with trace");

        Assert.Multiple(() =>
        {
            Assert.That(sink.Events, Has.Count.EqualTo(2));
            Assert.That(sink.Events[0].Exception, Is.SameAs(error));
            Assert.That(sink.Events[0].TraceId, Is.Null);
            Assert.That(sink.Events[1].TraceId, Is.EqualTo(activity.TraceId));
            Assert.That(sink.Events[1].SpanId, Is.EqualTo(activity.SpanId));
        });
    }

    private sealed class CapturingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
