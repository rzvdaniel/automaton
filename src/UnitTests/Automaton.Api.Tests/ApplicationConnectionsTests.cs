using Automaton.Core.Models;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class ApplicationConnectionsTests
{
    [TestCase("/select/*", true)]
    [TestCase("/select/logs", true)]
    [TestCase("/*", false)]
    [TestCase("/", false)]
    [TestCase("select", false)]
    [TestCase("/a/../b", false)]
    [TestCase("/a/./b", false)]
    [TestCase("/a//b", false)]
    [TestCase("/a%2fb", false)]
    [TestCase("/a;b", false)]
    [TestCase("/a/*/b", false)]
    public void AnOfferNamesPlainPaths(string path, bool valid)
        => Assert.That(Errors(new() { Offers = [Offer(path: path)] }), valid ? Is.Empty : Is.Not.Empty);

    [TestCase("search", "GET", "Search all logs", true)]
    [TestCase("Search", "GET", "Search all logs", false)]
    [TestCase("search", "get", "Search all logs", false)]
    [TestCase("search", "CONNECT", "Search all logs", false)]
    [TestCase("search", "GET", "", false)]
    [TestCase("search", "GET", "two\nlines", false)]
    [TestCase("search", "GET", "turned \u202Earound", false)]
    public void AnOfferHasANameMethodsAndOneLineOfText(string name, string method, string summary, bool valid)
        => Assert.That(Errors(new() { Offers = [Offer(name, method, summary)] }), valid ? Is.Empty : Is.Not.Empty);

    [Test]
    public void AConnectionCannotTakeAVariableTheAppAlreadyUses()
    {
        Assert.That(Errors(new() { Connections = [Asks("LOGS")] }), Is.Empty);
        Assert.That(Errors(new() { Connections = [Asks("AUTOMATON_X")] }), Is.Not.Empty);
        Assert.That(Errors(new() { Connections = [Asks("AUTOMATON")] }), Is.Not.Empty);
        Assert.That(Errors(new() { Connections = [Asks("LOGS"), Asks("LOGS")] }), Is.Not.Empty);
        Assert.That(Errors(new() { Connections = [Asks("LOGS")], Secrets = [new() { Name = "LOGS_TOKEN" }] }), Is.Not.Empty);
        Assert.That(Errors(new() { Connections = [Asks("LOGS")], Settings = [new() { Name = "LOGS_URL" }] }), Is.Not.Empty);
    }

    [Test]
    public void AnAppThatCannotReceiveATokenCannotAsk()
        => Assert.That(Errors(new() { Connections = [Asks("LOGS")], Compose = new() }), Has.Some.Contains("a Compose app receives no secrets"));

    [TestCase("/search/*", "/search", true)]
    [TestCase("/search/*", "/Search/all", true)]
    [TestCase("/search/a", "/search/*", true)]
    [TestCase("/search/*", "/searching", false)]
    [TestCase("/search/a", "/search/b", false)]
    public void OverlapIsFoundInBothDirections(string first, string second, bool overlap)
        => Assert.That(ApplicationConnections.PathsOverlap(first, second), Is.EqualTo(overlap));

    private static IReadOnlyList<string> Errors(ApplicationContract contract) => [.. ApplicationContractValidator.Validate(contract)];
    private static ApplicationConnectionDeclaration Asks(string name) => new() { Name = name, App = "logs", Offer = "search" };
    private static ApplicationOfferDeclaration Offer(string name = "search", string method = "GET", string summary = "Search", string path = "/a")
        => new() { Name = name, Summary = summary, Allow = [new() { Methods = [method], Path = path }] };
}
