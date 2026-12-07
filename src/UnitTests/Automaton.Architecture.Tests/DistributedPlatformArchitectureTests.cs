using System.Xml.Linq;
using NUnit.Framework;

namespace Automaton.Architecture.Tests;

[TestFixture]
public sealed class DistributedPlatformArchitectureTests
{
    [Test]
    public void CoreHasNoProjectDependencies()
        => AssertProjectReferencesExactly("Automaton.Core", []);

    [Test]
    public void MessagingHasNoProjectDependencies()
        => AssertProjectReferencesExactly("Automaton.Messaging", []);

    [Test]
    public void InfrastructureDoesNotDependOnHigherLevelOrHostProjects()
        => AssertForbiddenProjectReferences(
            "Automaton.Infrastructure",
            ["Automaton.Api", "Automaton.Runner", "Automaton.Worker", "Automaton.Cli"]);

    [Test]
    public void RunnerDoesNotDependOnControlPlaneOrInfrastructureProjects()
        => AssertForbiddenProjectReferences(
            "Automaton.Runner",
            ["Automaton.Api", "Automaton.Infrastructure", "Automaton.Worker", "Automaton.Cli"]);

    [Test]
    public void WorkerDoesNotDependOnApiRunnerOrCliProjects()
        => AssertForbiddenProjectReferences(
            "Automaton.Worker",
            ["Automaton.Api", "Automaton.Runner", "Automaton.Cli"]);

    [Test]
    public void CliDoesNotDependOnServerRunnerWorkerOrInfrastructureProjects()
        => AssertForbiddenProjectReferences(
            "Automaton.Cli",
            ["Automaton.Api", "Automaton.Infrastructure", "Automaton.Runner", "Automaton.Worker"]);

    [Test]
    public void ApiDoesNotDependOnRunnerWorkerOrCliProjects()
        => AssertForbiddenProjectReferences(
            "Automaton.Api",
            ["Automaton.Runner", "Automaton.Worker", "Automaton.Cli"]);

    [Test]
    public void RunnerAndCliDoNotDependOnIdentityProject()
    {
        AssertForbiddenProjectReferences("Automaton.Runner", ["Automaton.Identity"]);
        AssertForbiddenProjectReferences("Automaton.Cli", ["Automaton.Identity"]);
    }

    [Test]
    public void AiProjectsDoNotDependOnInfrastructureOrIdentityProjects()
    {
        string[] forbidden = ["Automaton.Infrastructure", "Automaton.Identity"];
        AssertForbiddenProjectReferences("Automaton.Ai", forbidden);
        AssertForbiddenProjectReferences("Automaton.AiGuidance", forbidden);
        AssertForbiddenProjectReferences("Automaton.Mcp", forbidden);
    }

    [Test]
    public void IdentityOnlyDependsOnCoreAndInfrastructureProjects()
    {
        var allowed = new[] { "Automaton.Core", "Automaton.Infrastructure" };
        var unexpected = GetProjectReferences("Automaton.Identity").Except(allowed).ToArray();
        Assert.That(unexpected, Is.Empty, "Automaton.Identity may only reference Core and Infrastructure.");
    }

    private static void AssertProjectReferencesExactly(string projectName, IReadOnlyCollection<string> expected)
    {
        var actual = GetProjectReferences(projectName);
        Assert.That(actual, Is.EqualTo(expected.OrderBy(name => name, StringComparer.Ordinal).ToArray()), projectName);
    }

    private static void AssertForbiddenProjectReferences(
        string projectName,
        IReadOnlyCollection<string> forbidden)
    {
        var actual = GetProjectReferences(projectName);

        Assert.Multiple(() =>
        {
            foreach (var forbiddenProject in forbidden)
            {
                Assert.That(
                    actual,
                    Does.Not.Contain(forbiddenProject),
                    $"{projectName} must not reference {forbiddenProject}.");
            }
        });
    }

    [Test]
    public void IssueForUserAsyncIsCalledOnlyFromPasswordSignInAndTheSessionIssuer()
    {
        var allowed = new[] { "SignInUserQueryHandler.cs", "AuthTokenService.cs" };
        var callers = Directory.EnumerateFiles(Path.Combine(FindRepositoryRoot(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}UnitTests{Path.DirectorySeparatorChar}")
                && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(path => File.ReadAllText(path).Contains("IssueForUserAsync"))
            .Select(Path.GetFileName)
            .Order()
            .ToArray();

        Assert.That(callers, Is.EquivalentTo(allowed));
    }

    [Test]
    public void TwoFactorFilesDoNotUseMvcApiOrMediatR()
    {
        var folder = Path.Combine(FindRepositoryRoot(), "src", "Automaton.Identity", "TwoFactor");
        var forbidden = new System.Text.RegularExpressions.Regex(@"Microsoft\.AspNetCore\.Mvc|MediatR|Automaton\.Api(?!\.(Entities|Data)\b)");
        var offenders = Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
            .Where(path => forbidden.IsMatch(File.ReadAllText(path)))
            .Select(Path.GetFileName)
            .ToArray();

        Assert.That(Directory.EnumerateFiles(folder, "*.cs"), Is.Not.Empty);
        Assert.That(offenders, Is.Empty);
    }

    private static string[] GetProjectReferences(string projectName)
    {
        var projectPath = Path.Combine(
            FindRepositoryRoot(),
            "src",
            projectName,
            $"{projectName}.csproj");

        var actual = XDocument.Load(projectPath)
            .Descendants("ProjectReference")
            .Select(reference => Path.GetFileNameWithoutExtension(reference.Attribute("Include")?.Value?.Replace('\\', '/')))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        return actual!;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "AGENTS.md")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
