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
    Func<CancellationToken, Task> reportAddress,
    ILogger logger,
    Func<bool>? isEnabled = null) : BackgroundService, IAppRouteSwitch
{
    public const string SettingName = "AUTOMATON_APP_GATEWAY";
    private const int ChecksBeforeUnhealthy = 2;
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan JoinAgainAfter = TimeSpan.FromMinutes(1);
    private readonly HttpClient http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(3) };
    private readonly SemaphoreSlim routes = new(1, 1);
    private readonly HashSet<DeploymentRuntimeKey> joined = [];
    private AppGatewayInstance? instance;
    private GatewayFallback? runner;
    private volatile string? currentUrl;
    private int failedChecks;
    private DateTime joinedSince;
    private string? lastProblem;
    private bool switchedOff;

    internal static string OnFile { get; set; } = "/app/config/app-gateway-on";

    internal TimeSpan SwitchTimeout { get; init; } = TimeSpan.FromSeconds(10);

    internal TimeSpan RouteChangeTime { get; init; } = TimeSpan.FromSeconds(5);

    public static bool Enabled
        => (string.Equals(Environment.GetEnvironmentVariable(SettingName), "true", StringComparison.OrdinalIgnoreCase) || File.Exists(OnFile))
            && AppNetworkService.Active && RunnerGatewayAccess.Published() is not null;

    private bool On => (isEnabled ?? (() => Enabled))();

    public string? CurrentUrl => currentUrl;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // Before the Runner connects: the first address the server hears must already be the gateway's.
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(SwitchTimeout);
            if (On && await container.FindAsync(limit.Token) is { Running: true } found && await VersionAsync(found, limit.Token) > 0)
                (instance, currentUrl) = (found, found.Url);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested) { Report(exception); }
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

    internal async Task RunOnceAsync(bool check, CancellationToken token)
    {
        try
        {
            if (check) await CheckAsync(token);
            else if (instance is not null && On) await SyncAsync(token);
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
        var ensured = await container.EnsureAsync(token);
        if (ensured?.Id != instance?.Id)
        {
            await routes.WaitAsync(token);
            try { joined.Clear(); (instance, runner) = (ensured, null); }
            finally { routes.Release(); }
        }
        if (ensured is null) return;
        if (await SyncAsync(token) is { } version && await ReachesAsync(ensured, version, token))
        {
            (failedChecks, lastProblem) = (0, null);
            await UseAsync(ensured.Url, token);
        }
        else await CountFailureAsync(token);
    }

    private async Task SwitchOffAsync(CancellationToken token)
    {
        if (switchedOff || AppGatewayContainer.Name is null || AppNetworkService.SelfContainer is null && isEnabled is null) return;
        await UseAsync(null, token);
        if (await container.FindAsync(token) is not null)
        {
            await Task.Delay(RouteChangeTime, token);
            await container.RemoveAsync(token);
        }
        (instance, switchedOff) = (null, true);
    }

    private async Task CountFailureAsync(CancellationToken token)
    {
        if (++failedChecks >= ChecksBeforeUnhealthy) await UseAsync(null, token);
    }

    private async Task UseAsync(string? url, CancellationToken token)
    {
        if (currentUrl == url) return;
        currentUrl = url;
        logger.LogInformation("App traffic goes through {Gateway}.", url ?? "the Runner's own gateway");
        await reportAddress(token);
    }

    private async Task<long?> SyncAsync(CancellationToken token)
    {
        await routes.WaitAsync(token);
        try
        {
            runner ??= await container.RunnerAddressAsync(token);
            var wanted = writer.Current(runner);
            if (DateTime.UtcNow - joinedSince > JoinAgainAfter) { joined.Clear(); joinedSince = DateTime.UtcNow; }
            joined.IntersectWith(wanted.Routes.Select(route => new DeploymentRuntimeKey(route.AppId, route.TargetId)));
            var reachable = new List<GatewayRoute>();
            foreach (var route in wanted.Routes)
            {
                var key = new DeploymentRuntimeKey(route.AppId, route.TargetId);
                if (!joined.Contains(key))
                {
                    try { await appNetworks.JoinAsync(route.AppId, route.TargetId, AppGatewayContainer.Name!, token); }
                    catch (Exception exception) when (exception is InvalidOperationException or JsonException)
                    {
                        Report(exception);
                        continue;
                    }
                    joined.Add(key);
                }
                reachable.Add(route);
            }
            return writer.Write(wanted with { Routes = reachable });
        }
        finally { routes.Release(); }
    }

    public async Task WaitUntilSwitchedAsync(CancellationToken token)
    {
        if (currentUrl is null || instance is not { } used) return;
        try
        {
            if (await SyncAsync(token) is { } version && await ReachesAsync(used, version, token)) return;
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
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{gateway.Url}/gateway-routes");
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
