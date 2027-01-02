using System.CommandLine;
using Automaton.Cli.Commands;
using Automaton.Cli.Models;
using Automaton.Cli.Services;
using NUnit.Framework;

namespace Automaton.Cli.Tests;

/// <summary>A folder made by someone else never decides where a password goes (#3005).</summary>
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
