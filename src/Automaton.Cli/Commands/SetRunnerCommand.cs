using Automaton.Cli.Services;
using System.CommandLine;

namespace Automaton.Cli.Commands;

public static class SetRunnerCommand
{
    public static Command Build(ConfigService config)
    {
        var runnerArgument = new Argument<string?>("runner", () => null, "Runner ID, slug, or exact Runner name");
        var clearOption = new Option<bool>("--clear", "Clear the Live target's Runner assignment");
        var cleanupOption = new Option<bool>("--cleanup-runtime",
            "Stop and remove the deployed runtime from the current Runner before changing it; redeploy afterwards");
        var abandonOption = new Option<bool>("--abandon-offline-runtime",
            "Admin only: move the target off a lost Runner without cleaning its machine; redeploy and restore data afterwards");
        var jsonOption = new Option<bool>("--json", "Print the result as JSON");
        var command = new Command("set-runner", "Assign or clear the Runner for the Live environment")
        {
            runnerArgument,
            clearOption,
            cleanupOption,
            abandonOption,
            jsonOption
        };
        command.SetHandler((string? runner, bool clear, bool cleanupRuntime, bool abandonOffline, bool asJson) =>
            SetRunnerCommandHandler.HandleAsync(config, runner, clear, asJson, cleanupRuntime, abandonOffline),
            runnerArgument, clearOption, cleanupOption, abandonOption, jsonOption);
        return command;
    }
}
