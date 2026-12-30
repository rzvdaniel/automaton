using Automaton.Cli.Commands;
using Automaton.Cli.Models;
using Automaton.Cli.Services;
using NUnit.Framework;
using Spectre.Console;

namespace Automaton.Cli.Tests.Services;

[TestFixture, NonParallelizable]
public sealed class CliDiagnosticsWriterTests
{
    [Test]
    public void TheTableShowsMessagesWithSquareBrackets()
    {
        var written = Written(() => CliDiagnosticsWriter.Write(new CommandDiagnosticResult
        {
            Checks = [new("appLink", false, "connections[].name [/x] a[b")], NextSteps = ["Fix secrets[].name"]
        }));

        Assert.That(written, Does.Contain("connections[].name").And.Contain("[/x]").And.Contain("a[b").And.Contain("Fix secrets[].name"));
    }

    [Test]
    public void DeployShowsNextStepsWithSquareBrackets()
        => Assert.That(Written(() => DeployCommand.WriteResult(new DeployResult { NextSteps = ["Fix connections[].name [/x]"] }, false, false, false)),
            Does.Contain("Fix connections[].name [/x]"));

    [Test]
    public void DeployNamesAnAppWithSquareBrackets()
        => Assert.That(Written(() =>
        {
            var headingWritten = false;
            DeployCommand.WriteDeployHeading("My [/x] app", "id", null, new DeploymentTargetInfo("1", "Live", "live", true, "ready", null, null), null, false, false, ref headingWritten);
        }), Does.Contain("Deploying My [/x] app"));

    [Test]
    public void NewShowsNamesAndServerMessagesWithSquareBrackets()
    {
        var created = Written(() => NewCommandHandler.WriteResult(new NewAppResult { Success = true, Name = "My [/x] app" }, "dir", false));
        var refused = Written(() => NewCommandHandler.WriteResult(new NewAppResult
        {
            Checks = [new(CommandDiagnosticCheckNames.LocalScaffold, true, "ok"), new(CommandDiagnosticCheckNames.CreateApp, false, "Refused [/x]")]
        }, "dir", false));

        Assert.That(created, Does.Contain("My [/x] app"));
        Assert.That(refused, Does.Contain("Remote app creation failed: Refused [/x]"));
    }

    private static string Written(Action write)
    {
        var before = AnsiConsole.Console;
        using var written = new StringWriter();
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(written), Ansi = AnsiSupport.No, ColorSystem = ColorSystemSupport.NoColors
        });
        try
        {
            write();
        }
        finally { AnsiConsole.Console = before; }

        return written.ToString();
    }
}
