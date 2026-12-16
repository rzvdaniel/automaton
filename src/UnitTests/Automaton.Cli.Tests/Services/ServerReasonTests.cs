using Automaton.Cli.Services;
using NUnit.Framework;

namespace Automaton.Cli.Tests.Services;

[TestFixture]
public class ServerReasonTests
{
    [Test]
    public void ValidationProblem_ShowsTheErrorsText_NotTheGenericTitle()
    {
        var body = """{"title":"One or more validation errors occurred.","status":400,"errors":{"":["Failed to read the request form. Request body too large."]}}""";

        Assert.That(AutomatonApiClient.ServerReason(body), Is.EqualTo("Failed to read the request form. Request body too large."));
    }

    [Test]
    public void ErrorProperty_IsUsed()
        => Assert.That(AutomatonApiClient.ServerReason("""{"error":"No package file."}"""), Is.EqualTo("No package file."));

    [Test]
    public void TitleOnly_FallsBackToTitle()
        => Assert.That(AutomatonApiClient.ServerReason("""{"title":"Bad request"}"""), Is.EqualTo("Bad request"));
}
