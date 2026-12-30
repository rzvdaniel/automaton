using System.Text.Json;
using Automaton.Cli.Commands;
using NUnit.Framework;

namespace Automaton.Cli.Tests.Commands;

[TestFixture]
public sealed class ConnectionsCommandTests
{
    [Test]
    public void ThePersonSeesBothAppsAndTheRealPathsBeforeDeciding()
    {
        var view = JsonDocument.Parse("""
            { "name": "LOGS", "status": "waiting", "wantedApp": "logs", "offer": "search", "summary": "Search", "cannot": null,
              "app": { "id": "1", "name": "Log Stats", "owner": "Ana", "source": "acme/apps/log-stats", "audience": "me" },
              "provider": { "id": "2", "name": "Logs", "owner": "Ben", "source": null, "audience": "server" },
              "allowed": [], "waiting": ["GET /search/*", "DELETE /data/*"], "needsAdministrator": true, "alsoUses": ["Mail"], "choices": [] }
            """).RootElement;

        var text = ConnectionsCommand.Describe(view);

        Assert.That(text, Does.Contain("LOGS: Log Stats [1, of Ana, open to: me, from acme/apps/log-stats] -> Logs [2, of Ben, open to: server]"));
        Assert.That(text, Does.Contain("waiting, needs a system administrator"));
        Assert.That(text, Does.Contain("waiting: GET /search/*, DELETE /data/*"));
        Assert.That(text, Does.Contain("the asking app also uses: Mail"));
        Assert.That(text, Does.Not.Contain("says it cannot"));
    }
}
