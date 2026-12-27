using System.Net.Sockets;
using Automaton.Runner.Console.Services;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

public sealed class RunnerRuntimeNetworkPolicyTests
{
    [Test]
    public async Task ConnectionRefusedAtExpiredProbeDeadlineRemainsAReadinessFailure()
    {
        using var deadline = new CancellationTokenSource();
        await deadline.CancelAsync();
        var error = new SocketException((int)SocketError.ConnectionRefused);
        Assert.That(deadline.IsCancellationRequested, Is.True);
        Assert.That(RunnerRuntimeNetworkPolicy.IsReadinessProbeFailure(error, CancellationToken.None), Is.True);
        Assert.That(RunnerRuntimeNetworkPolicy.IsReadinessProbeFailure(new TaskCanceledException(), CancellationToken.None), Is.True);
    }

    [Test]
    public async Task CallerCancellationIsNeverConvertedToReadinessRetry()
    {
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();
        Assert.That(RunnerRuntimeNetworkPolicy.IsReadinessProbeFailure(
            new SocketException((int)SocketError.ConnectionRefused), caller.Token), Is.False);
        Assert.That(RunnerRuntimeNetworkPolicy.IsReadinessProbeFailure(new TaskCanceledException(), caller.Token), Is.False);
        Assert.That(RunnerRuntimeNetworkPolicy.IsReadinessProbeFailure(new InvalidOperationException(), CancellationToken.None), Is.False);
    }

    [Test]
    public async Task ReadinessAcceptsARedirectWithoutFollowingIt()
    {
        using var app = new TcpListener(System.Net.IPAddress.Loopback, 0);
        using var elsewhere = new TcpListener(System.Net.IPAddress.Loopback, 0);
        app.Start();
        elsewhere.Start();
        var target = ((System.Net.IPEndPoint)elsewhere.LocalEndpoint).Port;
        var answer = Task.Run(async () =>
        {
            using var client = await app.AcceptTcpClientAsync();
            var stream = client.GetStream();
            _ = await stream.ReadAsync(new byte[4096]);
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{target}/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
        });

        await new RunnerRuntimeNetworkPolicy(new RunnerRuntimeRegistry()).WaitForReadinessAsync(
            ((System.Net.IPEndPoint)app.LocalEndpoint).Port, new Automaton.Core.Models.ApplicationHealthSpec { Path = "/", StartupTimeoutSeconds = 10 },
            CancellationToken.None, host: "127.0.0.1");
        await answer;

        Assert.That(elsewhere.Pending(), Is.False);
    }

    [Test]
    public void ReadinessFailsAtOnceWhenTheContainerHasExited_NotAfterTheStartupTimeout()
    {
        var policy = new RunnerRuntimeNetworkPolicy(new RunnerRuntimeRegistry());
        var started = DateTime.UtcNow;
        var error = Assert.ThrowsAsync<InvalidOperationException>(() => policy.WaitForReadinessAsync(
            1, new Automaton.Core.Models.ApplicationHealthSpec { StartupTimeoutSeconds = 120 }, CancellationToken.None,
            _ => Task.FromResult(false)));
        Assert.That(error!.Message, Does.Contain("exited"));
        Assert.That(DateTime.UtcNow - started, Is.LessThan(TimeSpan.FromSeconds(20)));
    }
}
