using System.Collections.Concurrent;
using System.Security.Claims;
using Automaton.Api.Authentication;
using Automaton.Api.Data;
using Microsoft.AspNetCore.SignalR;

namespace Automaton.Api.Hubs;

public sealed class AppLogViewers(IServiceScopeFactory scopes, ILogger<AppLogViewers> logger) : BackgroundService
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, HubCallerContext> viewers = new();

    public void Add(HubCallerContext viewer) => viewers[viewer.ConnectionId] = viewer;

    public void Remove(string connectionId) => viewers.TryRemove(connectionId, out _);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(CheckEvery);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await CloseEndedAsync(stoppingToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning(error, "Could not check who still may follow app logs");
            }
        }
    }

    internal async Task CloseEndedAsync(CancellationToken cancellationToken)
    {
        if (viewers.IsEmpty) return;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        foreach (var (id, viewer) in viewers)
        {
            if (await StudioSession.MayContinueAsync(db, viewer.User ?? new ClaimsPrincipal(), cancellationToken)) continue;
            Remove(id);
            viewer.Abort();
        }
    }
}
