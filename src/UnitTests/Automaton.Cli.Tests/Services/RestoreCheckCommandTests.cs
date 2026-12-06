using System.Net;
using System.Text;
using Automaton.Cli.Commands;
using Automaton.Cli.Services;
using NUnit.Framework;

namespace Automaton.Cli.Tests.Services;

[TestFixture]
public class RestoreCheckCommandTests
{
    private const string Current = """{"enabled":true,"schedule":"daily","nextRunAt":"2026-12-07T03:00:00Z","latest":{"state":"proven","checkedAt":"2026-12-06T03:00:00Z","message":"ok"},"requestPending":false}""";

    [Test]
    public async Task StatusReadsTheRestoreCheckAndPrintsIt()
    {
        var (output, calls) = await RunAsync((client, writer) => RestoreCheckCommand.ShowAsync(client, false, writer, CancellationToken.None));
        Assert.That(calls, Is.EqualTo(new[] { "GET api/Install/backups/restore-check" }));
        Assert.That(output, Does.Contain("Restore check: on, daily").And.Contain("Last result: proven"));
    }

    [Test]
    public async Task SetOffKeepsTheScheduleAndPutsIt()
    {
        var (output, calls) = await RunAsync((client, writer) => RestoreCheckCommand.SetAsync(client, false, true, null, false, writer, CancellationToken.None));
        Assert.That(calls, Is.EqualTo(new[] { "GET api/Install/backups/restore-check", """PUT api/Install/backups/restore-check {"enabled":false,"schedule":"daily"}""" }));
        Assert.That(output, Does.Contain("Restore check set off, daily"));
    }

    [Test]
    public async Task SetOnWithAScheduleNeedsNoRead()
    {
        var (output, calls) = await RunAsync((client, writer) => RestoreCheckCommand.SetAsync(client, true, false, "weekly", false, writer, CancellationToken.None));
        Assert.That(calls, Is.EqualTo(new[] { """PUT api/Install/backups/restore-check {"enabled":true,"schedule":"weekly"}""" }));
        Assert.That(output, Does.Contain("Restore check set on, weekly"));
    }

    [Test]
    public void AnInvalidScheduleIsRejectedBeforeAnyCall()
    {
        var calls = new List<string>();
        using var http = new HttpClient(new Handler(calls)) { BaseAddress = new Uri("https://api.example.test/") };
        using var client = new AutomatonApiClient(http, "ak_test");
        var exception = Assert.ThrowsAsync<InvalidOperationException>(() => RestoreCheckCommand.SetAsync(client, true, false, "hourly", false, new StringWriter(), CancellationToken.None));
        Assert.That(exception!.Message, Does.Contain("daily, weekly, monthly"));
        Assert.That(calls, Is.Empty);
    }

    [Test]
    public async Task RunPostsTheRunRequest()
    {
        var (output, calls) = await RunAsync((client, writer) => RestoreCheckCommand.RunAsync(client, false, writer, CancellationToken.None));
        Assert.That(calls, Is.EqualTo(new[] { "POST api/Install/backups/restore-check/run {}" }));
        Assert.That(output, Does.Contain("Restore check requested"));
    }

    private static async Task<(string Output, List<string> Calls)> RunAsync(Func<AutomatonApiClient, TextWriter, Task<bool>> action)
    {
        var calls = new List<string>();
        using var http = new HttpClient(new Handler(calls)) { BaseAddress = new Uri("https://api.example.test/") };
        using var client = new AutomatonApiClient(http, "ak_test");
        using var writer = new StringWriter();
        await action(client, writer);
        return (writer.ToString(), calls);
    }

    private sealed class Handler(List<string> calls) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : " " + await request.Content.ReadAsStringAsync(cancellationToken);
            calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath.TrimStart('/')}{body}");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(request.Method == HttpMethod.Get ? Current : "{}", Encoding.UTF8, "application/json") };
        }
    }
}
