using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Automaton.Runner.Console.Services;

public interface IAppRouteSwitch
{
    Task WaitUntilSwitchedAsync(CancellationToken token);
}

internal sealed class AppGatewayService(
    AppGatewayContainer container,
    GatewayRouteWriter writer,
    AppNetworkService appNetworks,
    Func<CancellationToken, Task<bool>> reportAddress,
    ILogger logger,
    Func<bool>? isEnabled = null) : BackgroundService, IAppRouteSwitch
{
    private const int ChecksBeforeUnhealthy = 2;
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan JoinAgainAfter = TimeSpan.FromMinutes(1);
    private readonly HttpClient http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(3) };
    private readonly SemaphoreSlim routes = new(1, 1);
    private readonly HashSet<(string Gateway, DeploymentRuntimeKey App)> joined = [];
    private readonly HashSet<string> joinedSites = [];
    private volatile AppGatewayInstance[] serving = [];
    private AppGatewayInstance? draining;
    private DateTime drainingSince;
    private DateTime replaceAfter;
    private AppGatewaySetup? setup;
    private volatile string? currentUrl;
    private volatile string? currentId;
    private int failedChecks;
    private DateTime joinedSince;
    private string? lastProblem;
    private bool switchedOff;
    private volatile bool reported;
    private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal static string OffFile { get; set; } = "/app/config/app-gateway-off";

    internal TimeSpan SwitchTimeout { get; init; } = TimeSpan.FromSeconds(10);

    internal TimeSpan DrainTime { get; init; } = TimeSpan.FromMinutes(10);

    internal TimeSpan ReplaceAgainAfter { get; init; } = TimeSpan.FromMinutes(10);

    internal TimeSpan RouteChangeTime { get; init; } = TimeSpan.FromSeconds(5);

    public static bool Enabled
        => !File.Exists(OffFile)
            && AppNetworkService.Active && RunnerGatewayAccess.Published() is not null;

    private bool On => (isEnabled ?? (() => Enabled))();

    public string? CurrentUrl => currentUrl;

    public string? CurrentId => currentId;

    public string? Problem { get; private set; }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // Before the Runner connects: the first address the server hears must already be the gateway's.
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(SwitchTimeout);
            if (On && await FindServingAsync(limit.Token) is { Running: true } found && await VersionAsync(found, limit.Token) > 0)
                (serving, currentUrl, currentId) = ([found], found.Url, HostName(found));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested) { Report(exception); }
        started.TrySetResult();
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick);
        var nextCheck = DateTime.MinValue;
        try
        {
            do
            {
                var check = DateTime.UtcNow >= nextCheck;
                if (check) nextCheck = DateTime.UtcNow + CheckInterval;
                await RunOnceAsync(check, stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task<AppGatewayInstance?> FindServingAsync(CancellationToken token)
        => AppGatewayContainer.Name is not { } name ? null
            : await container.FindAsync(name, token) ?? await container.FindAsync(AppGatewayContainer.NextName, token);

    internal async Task RunOnceAsync(bool check, CancellationToken token)
    {
        started.TrySetResult();
        try
        {
            if (check) await CheckAsync(token);
            else if (serving.Length > 0 && On) await SyncAsync(token);
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            Report(exception);
            if (check) await CountFailureAsync(token);
        }
    }

    private async Task CheckAsync(CancellationToken token)
    {
        if (!On)
        {
            await SwitchOffAsync(token);
            return;
        }
        switchedOff = false;
        writer.CreateFolder();
        setup ??= await container.SetupAsync(token);
        if (setup is null) return;
        var wantedImage = setup.ImageId ?? setup.Image;
        if (await FindOrStartAsync(wantedImage, token) is not { } gateway) return;
        if (serving is not [var known] || known != gateway) await ServeAsync(token, gateway);
        await FinishDrainingAsync(token);
        if (await SyncAsync(token) is { } version && await ReachesAsync(gateway, version, token))
        {
            (failedChecks, lastProblem) = (0, null);
            await UseAsync(gateway, token);
        }
        else await CountFailureAsync(token);
        if (gateway.Image == wantedImage) Problem = null;
        else if (DateTime.UtcNow >= replaceAfter) await ReplaceAsync(gateway, token);
    }

    private async Task<AppGatewayInstance?> FindOrStartAsync(string wantedImage, CancellationToken token)
    {
        var name = AppGatewayContainer.RequireName();
        var found = await container.FindAsync(name, token);
        if (found is { Running: false } && found.Image != wantedImage)
        {
            await container.RemoveAsync(name, token);
            found = null;
        }
        if (found is null && await container.FindAsync(AppGatewayContainer.NextName, token) is { } unfinished)
            await container.RenameAsync(unfinished, name, token);
        return await container.EnsureAsync(name, token);
    }

    private async Task ServeAsync(CancellationToken token, params AppGatewayInstance[] gateways)
    {
        await routes.WaitAsync(token);
        try { serving = gateways; }
        finally { routes.Release(); }
    }

    private async Task ReplaceAsync(AppGatewayInstance old, CancellationToken token)
    {
        // An interrupted replacement may have sent visitors to the unfinished gateway already.
        if (!reported) return;
        replaceAfter = DateTime.UtcNow + ReplaceAgainAfter;
        var nextName = AppGatewayContainer.NextName;
        try
        {
            if (await container.FindAsync(nextName, token) is { } unfinished && unfinished.Image != (setup!.ImageId ?? setup.Image))
            {
                await Task.Delay(RouteChangeTime, token);
                await container.RemoveAsync(nextName, token);
            }
            if (await container.EnsureAsync(nextName, token) is not { } next) return;
            await ServeAsync(token, old, next);
            if (await SyncAsync(token) is not { } version || !await ReachesAsync(next, version, token))
                throw new InvalidOperationException("The new app gateway does not answer.");
            await UseAsync(next, token);
            if (!reported) throw new InvalidOperationException("The server did not accept the new app gateway's address.");
            await Task.Delay(RouteChangeTime, token);
            await container.RemoveAsync(AppGatewayContainer.PreviousName, token);
            await container.RenameAsync(old, AppGatewayContainer.PreviousName, token);
            await container.RenameAsync(next, AppGatewayContainer.RequireName(), token);
            await ServeAsync(token, next with { Name = AppGatewayContainer.RequireName() });
            Problem = null;
            logger.LogInformation("The app gateway was replaced; the old one finishes its open connections.");
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            Problem = "Apps keep working through the previous one. The Runner tries again every 10 minutes; its log says what went wrong.";
            logger.LogWarning(exception, "The new app gateway did not start, so the old one keeps running. It is tried again in {Minutes} minutes.", ReplaceAgainAfter.TotalMinutes);
            await RestoreAsync(old, token);
        }
    }

    private async Task RestoreAsync(AppGatewayInstance old, CancellationToken token)
    {
        if (await container.FindAsync(AppGatewayContainer.RequireName(), token) is not { } current || current.Id != old.Id) return;
        await UseAsync(old, token);
        await ServeAsync(token, old);
        if (!reported) return;
        await Task.Delay(RouteChangeTime, token);
        await container.RemoveAsync(AppGatewayContainer.NextName, token);
    }

    private async Task FinishDrainingAsync(CancellationToken token)
    {
        var found = await container.FindAsync(AppGatewayContainer.PreviousName, token);
        if (found?.Id != draining?.Id) (draining, drainingSince) = (found, DateTime.UtcNow);
        if (draining is null || DateTime.UtcNow - drainingSince < DrainTime) return;
        await container.RemoveAsync(AppGatewayContainer.PreviousName, token);
        if (serving.All(gateway => gateway.Image != draining.Image)) await container.RemoveImageAsync(draining.Image, token);
        draining = null;
    }

    private async Task SwitchOffAsync(CancellationToken token)
    {
        if (switchedOff || AppGatewayContainer.Name is null || AppNetworkService.SelfContainer is null && isEnabled is null) return;
        var found = new List<string>();
        foreach (var name in AppGatewayContainer.AllNames)
            if (await container.FindAsync(name, token) is not null) found.Add(name);
        if (currentUrl is not null || found.Count > 0)
        {
            await UseAsync(null, token);
            if (!reported) return;
        }
        if (found.Count > 0) await Task.Delay(RouteChangeTime, token);
        foreach (var name in found) await container.RemoveAsync(name, token);
        (serving, draining, switchedOff, Problem) = ([], null, true, null);
    }

    private async Task CountFailureAsync(CancellationToken token)
    {
        if (++failedChecks >= ChecksBeforeUnhealthy) await UseAsync(null, token);
    }

    private static string HostName(AppGatewayInstance gateway) => gateway.Id[..Math.Min(12, gateway.Id.Length)];

    private async Task UseAsync(AppGatewayInstance? gateway, CancellationToken token)
    {
        var url = gateway?.Url;
        if (currentUrl == url && reported) return;
        if (currentUrl != url) logger.LogInformation("App traffic goes through {Gateway}.", url ?? "the Runner's own gateway");
        (currentUrl, currentId) = (url, gateway is null ? null : HostName(gateway));
        reported = await reportAddress(token);
    }

    private async Task<long?> SyncAsync(CancellationToken token)
    {
        await routes.WaitAsync(token);
        try
        {
            setup ??= await container.SetupAsync(token);
            var wanted = writer.Current(setup?.Runner);
            if (DateTime.UtcNow - joinedSince > JoinAgainAfter) { joined.Clear(); joinedSites.Clear(); joinedSince = DateTime.UtcNow; }
            joined.RemoveWhere(entry => !wanted.Routes.Any(route => route.AppId == entry.App.AppId && route.TargetId == entry.App.DeploymentTargetId));
            var reachable = new List<GatewayRoute>();
            foreach (var route in wanted.Routes)
                if (await JoinAsync(route, token)) reachable.Add(route);
            var sites = wanted.Sites is not null && await JoinSitesAsync(token) ? wanted.Sites : null;
            return writer.Write(wanted with { Routes = reachable, Sites = sites });
        }
        finally { routes.Release(); }
    }

    private async Task<bool> JoinAsync(GatewayRoute route, CancellationToken token)
    {
        foreach (var gateway in serving)
        {
            var key = (gateway.Id, new DeploymentRuntimeKey(route.AppId, route.TargetId));
            if (joined.Contains(key)) continue;
            try { await appNetworks.JoinAsync(route.AppId, route.TargetId, gateway.Id, token); }
            catch (Exception exception) when (exception is InvalidOperationException or JsonException)
            {
                Report(exception);
                return false;
            }
            joined.Add(key);
        }
        return true;
    }

    private async Task<bool> JoinSitesAsync(CancellationToken token)
    {
        foreach (var gateway in serving.Where(gateway => !joinedSites.Contains(gateway.Id)))
        {
            try { await appNetworks.JoinNamedAsync(MachineStaticServingContainer.NetworkName(), gateway.Id, token); }
            catch (InvalidOperationException exception)
            {
                Report(exception);
                return false;
            }
            joinedSites.Add(gateway.Id);
        }
        return true;
    }

    public async Task WaitUntilSwitchedAsync(CancellationToken token)
    {
        if (!On && currentUrl is null) return;
        try { await started.Task.WaitAsync(SwitchTimeout, token); }
        catch (TimeoutException) { return; }
        if (currentUrl is null || serving is not { Length: > 0 }) return;
        try
        {
            if (await SyncAsync(token) is { } version
                && (await Task.WhenAll(serving.Select(gateway => ReachesAsync(gateway, version, token)))).All(reached => reached)) return;
        }
        catch (Exception exception) when (!token.IsCancellationRequested) { Report(exception); }
        logger.LogWarning("The app gateway did not take the new routes in time; the Runner carries the app traffic until it does.");
        failedChecks = ChecksBeforeUnhealthy;
        await UseAsync(null, token);
        await Task.Delay(RouteChangeTime, token);
    }

    private async Task<bool> ReachesAsync(AppGatewayInstance gateway, long version, CancellationToken token)
    {
        for (var until = DateTime.UtcNow + SwitchTimeout; ;)
        {
            if (await VersionAsync(gateway, token) >= version) return true;
            if (DateTime.UtcNow >= until) return false;
            await Task.Delay(100, token);
        }
    }

    private async Task<long> VersionAsync(AppGatewayInstance gateway, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{gateway.CheckUrl}/gateway-routes");
            request.Headers.Add(RunnerGatewayAccess.SecretHeader, RunnerGatewayAccess.Secret);
            using var response = await http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode) return -1;
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            return document.RootElement.GetProperty("version").GetInt64();
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException
            || exception is OperationCanceledException && !token.IsCancellationRequested)
        {
            return -1;
        }
    }

    private void Report(Exception exception)
    {
        if (lastProblem == exception.Message) return;
        lastProblem = exception.Message;
        logger.LogWarning(exception, "The app gateway has a problem; it is tried again.");
    }

    public override void Dispose()
    {
        http.Dispose();
        routes.Dispose();
        base.Dispose();
    }
}
