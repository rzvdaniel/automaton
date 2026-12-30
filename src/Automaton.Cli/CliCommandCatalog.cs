using Automaton.Cli.Commands;
using Automaton.Cli.Services;
using System.CommandLine;

namespace Automaton.Cli;

internal static class CliCommandCatalog
{
    internal static RootCommand CreateRoot(ConfigService config)
    {
        var root = new RootCommand("Automaton CLI — create, deploy, and publish Automaton apps");
        root.AddGlobalOption(new Option<string?>("--profile", "Use a named server profile"));
        AddCommands(root, config);
        root.Name = "automaton";
        return root;
    }

    private static void AddCommands(RootCommand root, ConfigService config)
    {
        root.AddCommand(NewCommand.Build(config));
        root.AddCommand(SyncAiCommand.Build(config));
        root.AddCommand(LoginCommand.Build(config));
        root.AddCommand(ProfilesCommand.Build(config));
        root.AddCommand(KeysCommand.Build(config));
        root.AddCommand(LogoutCommand.Build(config));
        root.AddCommand(WhoAmICommand.Build(config));
        root.AddCommand(CreateCommand.Build(config));
        root.AddCommand(DeleteCommand.Build(config));
        root.AddCommand(StatusCommand.Build(config));
        root.AddCommand(CurrentRunnerCommand.Build(config));
        root.AddCommand(ValidateCommand.Build(config));
        root.AddCommand(ActionCommand.Build(config));
        root.AddCommand(SecretsCommand.Build(config));
        root.AddCommand(ProjectCommand.Build(config));
        root.AddCommand(PermissionsCommand.Build(config));
        root.AddCommand(ConnectionsCommand.Build(config));
        root.AddCommand(InitCommand.Build(config));
        root.AddCommand(LinkCommand.Build(config));
        root.AddCommand(DeployCommand.Build(config));
        root.AddCommand(OpenCommand.Build(config));
        root.AddCommand(DocsCommand.Build(config));
        root.AddCommand(LogsCommand.Build(config));
        root.AddCommand(PullCommand.Build(config));
        root.AddCommand(PublishCommand.Build(config));
        root.AddCommand(ShareCommand.Build(config));
        root.AddCommand(PauseCommand.BuildPause(config));
        root.AddCommand(PauseCommand.BuildResume(config));
        root.AddCommand(RunnersCommand.Build(config));
        root.AddCommand(InventoryCommands.BuildApps(config));
        root.AddCommand(InventoryCommands.BuildInstallationStatus(config));
        root.AddCommand(NotificationsCommand.Build(config));
        root.AddCommand(ServerCommand.Build(config));
        root.AddCommand(SetRunnerCommand.Build(config));
        root.AddCommand(ConfigCommand.Build(config));
        root.AddCommand(TargetCommand.Build(config));
        root.AddCommand(ListingCommand.Build(config));
        root.AddCommand(CatalogCommand.Build(config));
        root.AddCommand(ImportComposeCommand.Build());
    }

}
