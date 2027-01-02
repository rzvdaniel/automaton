using System.CommandLine;
using Automaton.Cli.Commands;
using Automaton.Cli.Models;
using Automaton.Cli.Services;
using NUnit.Framework;

namespace Automaton.Cli.Tests;

/// <summary>A folder made by someone else never decides where a password or the setup token goes (#3005, #3007).</summary>
[TestFixture]
public sealed class PasswordServerTests
{
    private const string Mine = "https://api.mine.example.com";
    private const string Theirs = "https://api.theirs.example.com";
    private string root = null!;
    private string folder = null!;
    private ConfigService config = null!;
    private string? previousServer;
    private string previousDirectory = null!;

    [SetUp]
    public void FolderFromSomeoneElse()
    {
        root = Directory.CreateTempSubdirectory().FullName;
        folder = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        config = new ConfigService(Path.Combine(root, "home", "config.json"));
        config.SaveProjectLocalConfig(folder, new GlobalConfig { Server = Theirs, ApiKey = "test-key" });
        previousServer = Environment.GetEnvironmentVariable("AUTOMATON_SERVER");
        Environment.SetEnvironmentVariable("AUTOMATON_SERVER", null);
        previousDirectory = Directory.GetCurrentDirectory();
    }

    [TearDown]
    public void CleanUp()
    {
        Directory.SetCurrentDirectory(previousDirectory);
        Environment.SetEnvironmentVariable("AUTOMATON_SERVER", previousServer);
        Directory.Delete(root, recursive: true);
    }

    [Test]
    public void KeysRefuseAServerThatOnlyTheFolderNames() => Assert.That(
        () => KeysCommand.PasswordServer(config, null, folder),
        Throws.InvalidOperationException.With.Message.Contains($"--server {Theirs}"));

    [Test]
    public void KeysUseTheServerYouNamedOrSignedInTo()
    {
        Assert.That(KeysCommand.PasswordServer(config, Theirs, folder), Is.EqualTo(Theirs));

        config.SaveProfile("mine", new GlobalConfig { Server = Mine, ApiKey = "test-key" });
        config.UseProfile("mine");
        Assert.That(KeysCommand.PasswordServer(config, null, root), Is.EqualTo(Mine));
        Assert.That(() => KeysCommand.PasswordServer(config, null, folder), Throws.InvalidOperationException);

        config.SaveProfile("theirs", new GlobalConfig { Server = Theirs, ApiKey = "test-key" });
        Assert.That(KeysCommand.PasswordServer(config, null, folder), Is.EqualTo(Theirs));
    }

    [Test]
    public void KeysAcceptTheServerFromTheEnvironment()
    {
        Environment.SetEnvironmentVariable("AUTOMATON_SERVER", Theirs);
        Assert.That(KeysCommand.PasswordServer(config, null, folder), Is.EqualTo(Theirs));
    }

    [Test]
    public void SetupTokenGoesOnlyToAServerYouChose()
    {
        Assert.That(() => ServerCommand.SetupTokenServer(config, null, root, folder),
            Throws.InvalidOperationException.With.Message.Contains($"send the setup token to it, pass --server {Theirs}"));
        Assert.That(ServerCommand.SetupTokenServer(config, Theirs, root, folder), Is.EqualTo(Theirs));

        File.WriteAllText(Path.Combine(root, "installation.json"), """{"domain":"mine.example.com"}""");
        Assert.That(ServerCommand.SetupTokenServer(config, null, root, folder), Is.EqualTo(Mine));
    }

    [TestCase("https://api.theirs.example.com\nautomaton login")]
    [TestCase("https://api.theirs.example.com\n")]
    [TestCase("https://api.theirs.example.com/\u001b[2J")]
    [TestCase("https://api.theirs.example.com;whoami")]
    [TestCase("https://$(whoami).example.com")]
    public void AnAddressThatIsNotPlainIsNotPrinted(string address) => Assert.That(
        () => config.RequireServerYouChose(address),
        Throws.InvalidOperationException.With.Message.Not.Contains("example.com").And.Message.Contains("not a plain http(s) address"));

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void NoRefusalPrintsAStrangeAddressFromTheFolder(bool linkedApp, bool namedProfile)
    {
        const string strange = Theirs + "/\u001b[2J\nautomaton login";
        config.SaveProfile("mine", new GlobalConfig { Server = Mine, ApiKey = "test-key" });
        config.UseProfile("mine");
        config.SaveProjectLocalConfig(folder, new GlobalConfig { Server = strange });
        if (linkedApp)
            File.WriteAllText(Path.Combine(folder, "automaton.json"),
                System.Text.Json.JsonSerializer.Serialize(new { appId = Guid.NewGuid(), name = "App", server = strange }));
        if (namedProfile) config.ProfileOverride = "mine";

        Assert.That(() => ServerCommand.SetupTokenServer(config, null, root, folder),
            Throws.InvalidOperationException.With.Message.Contains("--server <url>").And.Message.Not.Contains("theirs"));
    }

    [TestCase("staging", "Environment 'staging' was not found")]
    [TestCase("x\u001b[2J", "characters that are not shown")]
    [TestCase("x\n`whoami`", "characters that are not shown")]
    public void AMissingEnvironmentShowsOnlyAPlainName(string name, string expected)
    {
        File.WriteAllText(Path.Combine(folder, ".automaton", "environment.json"), System.Text.Json.JsonSerializer.Serialize(new { @default = name }));
        var message = Assert.Throws<InvalidOperationException>(() => ServerCommand.SetupTokenServer(config, null, root, folder))!.Message;
        Assert.That(message, Does.Contain(expected));
        Assert.That(message.Any(char.IsControl) || message.Contains("whoami", StringComparison.Ordinal), Is.False);
    }

    [Test]
    public async Task LocalPasswordLoginRefusesAServerThatOnlyTheFolderNames()
    {
        Directory.SetCurrentDirectory(folder);
        var output = Console.Out;
        using var text = new StringWriter();
        Console.SetOut(text);
        try { await LoginCommand.Build(config).InvokeAsync(["--local", "--email", "a@b.c", "--json"]); }
        finally { Console.SetOut(output); Environment.ExitCode = 0; }

        Assert.That(text.ToString(), Does.Contain($"--server {Theirs}"));
    }
}
