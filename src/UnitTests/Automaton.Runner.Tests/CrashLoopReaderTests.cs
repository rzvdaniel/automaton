using Automaton.Core.Models;
using Automaton.Runner.Console.Services;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

[TestFixture]
public sealed class CrashLoopReaderTests
{
    private static readonly Guid App = Guid.NewGuid();
    private static readonly Guid Target = Guid.NewGuid();

    [Test]
    public void ContainerNamesCarryTheAppAndTarget()
    {
        var name = $"/automaton-app-{App:N}-{Target:N}-{Guid.NewGuid():N}";
        Assert.That(CrashLoopReader.ParseName(name), Is.EqualTo(new CrashLoopingApp(App, Target)));
        Assert.That(CrashLoopReader.ParseName("/automaton-api"), Is.Null);
        Assert.That(CrashLoopReader.ParseName("/automaton-app-nope-nope-nope"), Is.Null);
        var json = $$"""[{"Id":"c1","Names":["{{name}}"]},{"Id":"c2","Names":["/other"]}]""";
        Assert.That(CrashLoopReader.ParseContainers(json).Select(item => item.ContainerId), Is.EqualTo(new[] { "c1" }));
    }

    [Test]
    public void InspectReadsRestartingAndCount()
    {
        Assert.That(CrashLoopReader.ParseInspect("""{"State":{"Restarting":true},"RestartCount":4}"""), Is.EqualTo((true, 4)));
        Assert.That(CrashLoopReader.ParseInspect("not json"), Is.Null);
    }

    [Test]
    public void RestartingNowOrRisingCountIsListed_AndRecoversWhenStable()
    {
        var reader = new CrashLoopReader();
        var app = new CrashLoopingApp(App, Target);
        Assert.That(reader.Evaluate([(app, "c1", false, 3)]), Is.Empty, "first sample has no baseline");
        Assert.That(reader.Evaluate([(app, "c1", false, 4)]), Is.EqualTo(new[] { app }), "count went up since the last report");
        Assert.That(reader.Evaluate([(app, "c1", false, 4)]), Is.Empty, "stable again");
        Assert.That(reader.Evaluate([(app, "c1", true, 4)]), Is.EqualTo(new[] { app }), "restarting now");
    }
}
