using Automaton.Cli.Commands;
using Automaton.Cli.Services;
using NUnit.Framework;

namespace Automaton.Cli.Tests.Commands;

[TestFixture]
public class CatalogUpdateCommandTests
{
    [Test]
    public void Update_TakesTheAppAndNoOptionThatCarriesASecretValue()
    {
        var update = CatalogUpdateCommand.Build(new ConfigService());

        Assert.That(update.Name, Is.EqualTo("update"));
        Assert.That(update.Arguments.Select(a => a.Name), Is.EqualTo(new[] { "app" }));
        Assert.That(update.Options.Select(o => o.Name), Is.EquivalentTo(
            new[] { "check", "confirm-edited", "secrets-file", "secrets-stdin", "secret-file", "wait", "no-schedules", "schedule", "json" }));
        Assert.That(update.Description, Does.Contain("--confirm-edited").And.Contain("--secrets-file"));
    }

    [TestCase("""{"available":false,"checked":false}""", true)]
    [TestCase("""{"available":false,"checked":true}""", false)]
    [TestCase("""{"available":false,"checked":null}""", false)]
    [TestCase("""{"available":false}""", false)]
    public void WasNotChecked_IsTrueOnlyWhenTheServerSaysTheCheckFailed(string json, bool expected) =>
        Assert.That(CatalogUpdateCommand.WasNotChecked(System.Text.Json.JsonDocument.Parse(json).RootElement), Is.EqualTo(expected));

    [TestCase("""{"available":false,"checked":null}""", "0123456789", "Nothing to check: Notes is at 0123456 and follows neither")]
    [TestCase("""{"available":false,"checked":null}""", "", "was not installed from a repository")]
    [TestCase("""{"available":false,"checked":null,"paused":true}""", "0123456789", "updates are stopped")]
    [TestCase("""{"available":false,"checked":true}""", "0123456789", "Up to date: Notes is at 0123456.")]
    [TestCase("""{"available":false}""", "0123456789", "Up to date: Notes is at 0123456.")]
    public void NothingNewer_SaysUpToDateOnlyWhenSomethingWasChecked(string json, string installed, string expected) =>
        Assert.That(CatalogUpdateCommand.NothingNewerText(System.Text.Json.JsonDocument.Parse(json).RootElement, "Notes", installed), Does.Contain(expected));

    [TestCase("aaaaaaa1", true, false)]
    [TestCase("aaaaaaa1", false, true)]
    [TestCase("bbbbbbb2", false, true)]
    public async Task Update_SendsTheCommitItShowed_AndRetriesWhileGitHubDoesNotAnswer(string latest, bool gitHubDown, bool readsTheContract)
    {
        const string appId = "11111111-1111-1111-1111-111111111111";
        var retry = latest == "aaaaaaa1";
        string? sent = null;
        var contracts = 0;
        var schedules = new List<string>();
        var deployed = false;
        using var http = new HttpClient(new Stub(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.EndsWith("action-schedules"))
            {
                schedules.Add(System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result).RootElement.GetProperty("name").GetString()!);
                return Json("{}");
            }
            if (path.Contains("/deploy-operations/"))
            {
                deployed = true;
                return Json("""{"status":"Succeeded"}""");
            }
            if (request.Method == HttpMethod.Post)
            {
                sent = request.Content!.ReadAsStringAsync().Result;
                return Json("""{"operationId":"22222222-2222-2222-2222-222222222222"}""");
            }
            if (path.EndsWith("/update"))
                return Json($$"""{"available":true,"installedCommit":"aaaaaaa1","latestCommit":"{{latest}}","deployFailed":{{(retry ? "true" : "false")}},"checked":{{(gitHubDown ? "false" : "true")}}}""");
            if (path.Contains("install-source"))
            {
                if (gitHubDown) return new(System.Net.HttpStatusCode.BadRequest) { Content = new StringContent("""{"message":"GitHub did not answer"}""") };
                contracts++;
                return Json($$"""{"application":{{Nightly}}}""");
            }
            return path.EndsWith(appId) ? Json($$"""{"id":"{{appId}}","name":"Notes","installedFromRepo":"acme/notes","installedFromFolder":"","application":{{(deployed ? Nightly : "{}")}}}""") : Json("[]");
        })) { BaseAddress = new Uri("https://api.example.com/") };
        using var client = new AutomatonApiClient(http, "test-key");

        var stderr = Console.Error;
        using var said = new StringWriter();
        Console.SetError(said);
        try { await CatalogUpdateCommand.UpdateAsync(client, appId, check: false, confirmEdited: false, [], [], secretsStdin: false, wait: false, asJson: false, noSchedules: false, []); }
        finally { Console.SetError(stderr); }
        Assert.That(said.ToString().Contains(CatalogUpdateCommand.WaitsText), Is.EqualTo(gitHubDown));

        Assert.That(sent, Is.Not.Null);
        Assert.That(System.Text.Json.JsonDocument.Parse(sent!).RootElement.GetProperty("commit").GetString(), Is.EqualTo(latest));
        Assert.That(contracts > 0, Is.EqualTo(readsTheContract));
        Assert.That(schedules, Is.EqualTo(new[] { "Notes: Nightly" }), "the default schedules are created, also from the app itself when GitHub does not answer");
    }

    private const string Nightly = """{"schedules":[{"name":"Nightly","action":"report","cron":"0 2 * * *"}]}""";

    [TestCase("""{"checked":true}""", true)]
    [TestCase("""{"checked":false}""", false)]
    [TestCase("""{"checked":null}""", null)]
    [TestCase("{}", null)]
    public void Checked_PassesTheServersAnswerOn(string json, bool? expected) =>
        Assert.That(CatalogUpdateCommand.Checked(System.Text.Json.JsonDocument.Parse(json).RootElement), Is.EqualTo(expected));

    [TestCase("""{"checkError":"That branch is gone."}""", "Could not check for updates: That branch is gone.")]
    [TestCase("""{"checkError":null}""", CatalogUpdateCommand.NotCheckedText)]
    public void NotCheckedReason_NamesTheServersReason(string json, string expected) =>
        Assert.That(CatalogUpdateCommand.NotCheckedReason(System.Text.Json.JsonDocument.Parse(json).RootElement), Is.EqualTo(expected));

    private static HttpResponseMessage Json(string body) => new(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }

    [Test]
    public void Catalog_HasTheUpdateCommand() =>
        Assert.That(CatalogCommand.Build(new ConfigService()).Subcommands.Select(c => c.Name), Does.Contain("update"));

    [Test]
    public void Short_CutsACommitToSevenCharacters()
    {
        Assert.That(CatalogUpdateCommand.Short("0123456789abcdef"), Is.EqualTo("0123456"));
        Assert.That(CatalogUpdateCommand.Short(""), Is.EqualTo(""));
    }
}

[TestFixture]
public class PermissionsAdminCommandsTests
{
    [Test]
    public void Permissions_HasListApproveAndReject()
    {
        var names = PermissionsCommand.Build(new ConfigService()).Subcommands.Select(c => c.Name);
        Assert.That(names, Is.SupersetOf(new[] { "status", "list", "approve", "reject" }));
    }

    [Test]
    public void Approve_TakesAppPermissionAndRunner()
    {
        var approve = PermissionsAdminCommands.BuildDecision(new ConfigService(), approve: true);
        Assert.That(approve.Arguments.Select(a => a.Name), Is.EqualTo(new[] { "app", "permission" }));
        Assert.That(approve.Options.Select(o => o.Name), Is.EquivalentTo(new[] { "runner", "json" }));
        Assert.That(PermissionsAdminCommands.BuildDecision(new ConfigService(), approve: false).Name, Is.EqualTo("reject"));
    }

    [TestCase("runner:maintain", null, false)]
    [TestCase("runner:maintain", "  ", false)]
    [TestCase("runner:maintain", "build-1", true)]
    [TestCase("backups:read", null, true)]
    [TestCase("backups:read", "build-1", false)]
    public void RunnerOption_IsRequiredOnlyForRunnerMaintain(string permission, string? runner, bool valid)
    {
        if (valid) Assert.DoesNotThrow(() => PermissionsAdminCommands.CheckRunnerOption(permission, runner));
        else Assert.Throws<InvalidOperationException>(() => PermissionsAdminCommands.CheckRunnerOption(permission, runner));
    }

    private static System.Text.Json.JsonElement Items(params (string Id, string Name)[] apps) =>
        System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(apps.Select(a => new { id = a.Id, name = a.Name }))).RootElement;

    [Test]
    public void PickApp_MatchesTheNameIgnoringCase()
        => Assert.That(PermissionsAdminCommands.PickApp(Items(("1", "Harbour"), ("2", "Other")), "harbour"), Is.EqualTo("1"));

    [Test]
    public void PickApp_RefusesNoMatchAndAmbiguousNames()
    {
        Assert.Throws<InvalidOperationException>(() => PermissionsAdminCommands.PickApp(Items(("1", "Harbour")), "missing"));
        Assert.Throws<InvalidOperationException>(() => PermissionsAdminCommands.PickApp(Items(("1", "Harbour"), ("2", "harbour")), "Harbour"));
    }

    private static readonly System.Text.Json.JsonElement Contract = System.Text.Json.JsonDocument.Parse(
        """{"secrets":[{"name":"HOOK","optional":true},{"name":"CHECKIN","optional":true},{"name":"TOKEN"}]}""").RootElement;

    [Test]
    public void RequiredSecrets_MissingOptionalNewSecretDoesNotBlock()
        => Assert.That(CatalogUpdateCommand.RequiredSecrets(Contract, ["HOOK"], []), Is.Empty);

    [Test]
    public void RequiredSecrets_MissingRequiredNewSecretBlocks()
        => Assert.That(CatalogUpdateCommand.RequiredSecrets(Contract, ["HOOK", "TOKEN"], ["CHECKIN"]), Is.EqualTo(new[] { "TOKEN" }));

    [Test]
    public void RequiredSecrets_ExplicitEmptyValueLeavesASecretUnsetWithoutBlocking()
    {
        var given = CatalogInstallValues.ReadSecrets(null, true, new StringReader("TOKEN=\nHOOK=https://x\n"));
        Assert.That(CatalogUpdateCommand.RequiredSecrets(Contract, ["TOKEN"], given.Keys.ToHashSet()), Is.Empty);
        Assert.That(CatalogInstallValues.WithoutEmpty(given).Keys, Is.EqualTo(new[] { "HOOK" }));
    }

    [Test]
    public void RequiredSecrets_RefusesASecretTheNewVersionDoesNotDeclare()
        => Assert.Throws<InvalidOperationException>(() => CatalogUpdateCommand.RequiredSecrets(Contract, [], ["NOPE"]));
}
