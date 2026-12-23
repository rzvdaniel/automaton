using System.Text.Json;
using Automaton.Api.Data;
using Automaton.Api.ServerCleanup;
using Automaton.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services;

public sealed record AppOutput(bool Available, IReadOnlyList<string> Lines, string? Message);

public sealed class AppOutputReader(
    ApplicationDbContext db, ResourceAuthorizationService authorization, UserContextService user, IRunnerMaintenanceCommands runnerCommands)
{
    public const int MaxLines = 200;
    public const int MaxLineChars = 2000;
    private static readonly TimeSpan RunnerTimeout = TimeSpan.FromSeconds(20);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public async Task<AppOutput> GetForManagerAsync(Guid appId, CancellationToken token)
    {
        var userId = user.GetUserId();
        if (!await authorization.AppExistsAsync(appId, token) || !await authorization.CanAccessAppAsync(appId, userId, token))
            throw new KeyNotFoundException("App not found");
        if (!await authorization.CanUpdateAppAsync(appId, userId, token))
            throw new UnauthorizedAccessException("You do not have permission to see this app's output.");
        return await ReadAsync(appId, userId, MaxLines, token) ?? new(false, [], "The app is not running, so it has no output to read.");
    }

    public async Task<AppOutput?> ReadAsync(Guid appId, Guid userId, int count, CancellationToken token)
    {
        var target = await db.AppDeploymentTargets.AsNoTracking()
            .Where(t => t.WebAppId == appId && t.ExecutionRunnerId != null && t.GenericRuntimeDeployed && !t.CleanupPending)
            .OrderByDescending(t => t.IsDefault).ThenBy(t => t.Id)
            .Select(t => new { t.Id, t.ExecutionRunnerId }).FirstOrDefaultAsync(token);
        if (target?.ExecutionRunnerId is not { } runnerId) return null;
        try
        {
            var request = new ReadAppLogsRequest(appId, target.Id, Math.Min(count, MaxLines));
            var json = await runnerCommands.SendAsync(runnerId, userId, AppActionCommand.Create("app-logs", request), RunnerTimeout, token);
            var result = json.Deserialize<ReadAppLogsResult>(Web);
            if (result is null || !result.Running) return new(false, [], "The app is not running, so it has no output to read.");
            var tail = result.Text.Split('\n').Where(l => l.Length > 0).TakeLast(count).Select(l => l.Length > MaxLineChars ? l[..MaxLineChars] : l).ToList();
            return new(true, tail, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(false, [], "The app's output could not be read from its Runner right now.");
        }
    }
}
