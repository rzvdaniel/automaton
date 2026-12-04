using Automaton.Runner.Console.Services;
using NUnit.Framework;
using Serilog;

namespace Automaton.Runner.Console.Tests;

[TestFixture]
public sealed class HubServiceStartupCleanupTests
{
    [Test]
    public void RunStartupCleanup_DoesNotThrowWhenCleanupFails()
    {
        var logger = new LoggerConfiguration().CreateLogger();
        Assert.DoesNotThrow(() => HubService.RunStartupCleanup(
            () => throw new IOException("folder unreadable"), logger));
    }

    [Test]
    public void RunStartupCleanup_RunsCleanupOnce()
    {
        var logger = new LoggerConfiguration().CreateLogger();
        var calls = 0;
        HubService.RunStartupCleanup(() => ++calls, logger);
        Assert.That(calls, Is.EqualTo(1));
    }
}
