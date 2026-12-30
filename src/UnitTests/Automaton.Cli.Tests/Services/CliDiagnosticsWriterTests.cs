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
        var before = AnsiConsole.Console;
        using var written = new StringWriter();
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(written), Ansi = AnsiSupport.No, ColorSystem = ColorSystemSupport.NoColors
        });
        try
        {
            CliDiagnosticsWriter.Write(new CommandDiagnosticResult
            {
                Checks = [new("appLink", false, "connections[].name [/x] a[b")], NextSteps = ["Fix secrets[].name"]
            });
        }
        finally { AnsiConsole.Console = before; }

        Assert.That(written.ToString(), Does.Contain("connections[].name").And.Contain("[/x]").And.Contain("a[b").And.Contain("Fix secrets[].name"));
    }
}
