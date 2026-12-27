using System.Diagnostics;
using Automaton.Core.Models;
using Automaton.Runner.Console.Services;
using NUnit.Framework;

namespace Automaton.Runner.Console.Tests;

[TestFixture, NonParallelizable]
public sealed class AppNetworkServiceTests
{
    private sealed class FakeDocker
    {
        public readonly List<string[]> Calls = [];
        public readonly Dictionary<string, (string Subnet, string Labels)> Networks = [];
        public string? ForeignSubnet;

        public Task<InfrastructureCommandResponse> Run(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken token)
        {
            Calls.Add([.. args]);
            var verb = args[2];
            if (verb == "inspect" && args[3] == "--format" && args[4].Contains(".Labels"))
                return Task.FromResult(Networks.TryGetValue(args[5], out var found)
                    ? Ok(found.Labels) : new InfrastructureCommandResponse { Error = "No such network" });
            if (verb == "ls") return Task.FromResult(Ok(string.Join('\n', Networks.Keys.Append("bridge"))));
            if (verb == "inspect")
                return Task.FromResult(Ok(string.Join(' ', Networks.Values.Select(n => n.Subnet).Append("172.17.0.0/16").Append(ForeignSubnet ?? ""))));
            if (verb == "create")
            {
                var labels = args.Select((a, i) => (a, i)).Where(p => p.a == "--label").Select(p => args[p.i + 1].Split('=', 2))
                    .ToDictionary(p => p[0], p => p[1]);
                Networks[args[^1]] = (args[args.ToList().IndexOf("--subnet") + 1], System.Text.Json.JsonSerializer.Serialize(labels));
            }
            if (verb == "rm") Networks.Remove(args[3]);
            return Task.FromResult(Ok(""));
        }

        private static InfrastructureCommandResponse Ok(string output) => new() { Success = true, Output = output };
    }

    private static readonly Guid App = Guid.NewGuid();
    private static readonly Guid Target = Guid.NewGuid();

    private static AppNetworkService Service(FakeDocker docker, params AppNetworkSubnet[] routes) => new(docker.Run, () => routes);

    [Test]
    public async Task Create_UsesLabelsAndASmallSubnet()
    {
        var docker = new FakeDocker();
        var name = await Service(docker).CreateOrFindAsync(App, Target, default);

        var create = docker.Calls.Single(c => c[2] == "create");
        Assert.That(create, Does.Contain("--subnet").And.Contain("10.200.0.0/28"));
        Assert.That(create, Does.Contain($"com.automaton.app-id={App}"));
        Assert.That(create, Does.Contain("com.automaton.managed=true"));
        Assert.That(create[^1], Is.EqualTo(name));
    }

    [Test]
    public async Task Create_TwiceForTheSameAppGivesOneNetwork()
    {
        var docker = new FakeDocker();
        var service = Service(docker);
        var first = await service.CreateOrFindAsync(App, Target, default);
        var second = await service.CreateOrFindAsync(App, Target, default);

        Assert.That(second, Is.EqualTo(first));
        Assert.That(docker.Calls.Count(c => c[2] == "create"), Is.EqualTo(1));
    }

    [Test]
    public async Task Create_AvoidsDockerNetworksAndHostRoutes()
    {
        var docker = new FakeDocker { ForeignSubnet = "10.200.0.0/27" };
        var route = AppNetworkSubnet.TryParse("10.200.0.32/28")!;
        await Service(docker, route).CreateOrFindAsync(App, Target, default);

        Assert.That(docker.Networks.Values.Single().Subnet, Is.EqualTo("10.200.0.48/28"));
    }

    [Test]
    public async Task ForeignLabels_AreRefusedByEveryOperation()
    {
        var docker = new FakeDocker();
        var service = Service(docker);
        docker.Networks[AppNetworkService.NetworkName(App, Target)] = ("10.1.0.0/28", "{\"com.automaton.managed\":\"true\"}");

        Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateOrFindAsync(App, Target, default));
        Assert.ThrowsAsync<InvalidOperationException>(() => service.JoinAsync(App, Target, "c", default));
        Assert.ThrowsAsync<InvalidOperationException>(() => service.LeaveAsync(App, Target, "c", default));
        Assert.ThrowsAsync<InvalidOperationException>(() => service.RemoveAsync(App, Target, default));
        Assert.That(docker.Calls.Any(c => c[2] is "rm" or "connect" or "disconnect"), Is.False);
    }

    [Test]
    public async Task JoinLeaveAndRemove_UseTheNetworkName()
    {
        var docker = new FakeDocker();
        var service = Service(docker);
        var name = await service.CreateOrFindAsync(App, Target, default);
        await service.JoinAsync(App, Target, "web", default);
        await service.LeaveAsync(App, Target, "web", default);
        await service.RemoveAsync(App, Target, default);

        Assert.That(docker.Calls.Any(c => c[2] == "connect" && c[3] == name && c[4] == "web"));
        Assert.That(docker.Calls.Any(c => c[2] == "disconnect" && c[^2] == name && c[^1] == "web"));
        Assert.That(docker.Networks, Is.Empty);
    }

    [Test]
    public void NoFreeSubnet_FailsWithAClearMessage()
    {
        var docker = new FakeDocker();
        var service = Service(docker, AppNetworkSubnet.TryParse("10.200.0.0/16")!);

        var error = Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateOrFindAsync(App, Target, default));
        Assert.That(error!.Message, Does.Contain("No free subnet"));
    }

    [Test]
    public void TwoTargetsOfOneApp_GetDifferentNames()
    {
        Assert.That(AppNetworkService.NetworkName(App, Target), Is.Not.EqualTo(AppNetworkService.NetworkName(App, Guid.NewGuid())));
    }

    [Test]
    public void SettingIsOffByDefault()
    {
        Assert.That(Environment.GetEnvironmentVariable(AppNetworkService.SettingName), Is.Null);
        Assert.That(AppNetworkService.Enabled, Is.False);
    }

    [Test]
    public async Task RealDocker_FortyNetworksOneContainerAllRemoved()
    {
        if (!await Docker("info", "--format", "{{.ServerVersion}}").ContinueWith(t => !t.IsFaulted && t.Result.Success))
        {
            if (Environment.GetEnvironmentVariable("CI") is not null) Assert.Fail("Docker is required in CI for this proof.");
            Assert.Ignore("Docker is not available on this host.");
        }
        var service = new AppNetworkService(async (args, timeout, token) => await Docker(args.Skip(1).ToArray()), AppNetworkService.ReadHostRoutes);
        var target = Guid.NewGuid();
        var apps = Enumerable.Range(0, 40).Select(_ => Guid.NewGuid()).ToList();
        var container = "automaton-appnet-test-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            foreach (var app in apps) await service.CreateOrFindAsync(app, target, default);
            Assert.That((await Docker("run", "-d", "--name", container, "alpine:3", "sleep", "60")).Success
                || (await Docker("run", "-d", "--name", container, "busybox", "sleep", "60")).Success);
            foreach (var app in apps) await service.JoinAsync(app, target, container, default);
            foreach (var app in apps) await service.LeaveAsync(app, target, container, default);
        }
        finally
        {
            await Docker("rm", "-f", container);
            foreach (var app in apps) await service.RemoveAsync(app, target, default);
        }
        var left = await Docker("network", "ls", "--quiet", "--filter", $"label=com.automaton.deployment-target-id={target}");
        Assert.That(left.Output.Trim(), Is.Empty);
    }

    private static async Task<InfrastructureCommandResponse> Docker(params string[] args)
    {
        var info = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new() { Success = process.ExitCode == 0, ExitStatus = process.ExitCode, Output = await output, Error = await error };
    }
}
