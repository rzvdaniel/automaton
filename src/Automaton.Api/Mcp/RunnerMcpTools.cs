using Automaton.Api.Authentication;
using Automaton.Api.Constants;
using Automaton.Api.Data;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Api.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using System.ComponentModel;

namespace Automaton.Api.Mcp;

/// <summary>Runner upgrades with the rights of <c>automaton runners upgrade</c>; connector keys, whose consent page promises no administrator rights, are refused.</summary>
[McpServerToolType]
public sealed class RunnerMcpTools(RunnerMcpManager manager)
{
    [McpServerTool(Name = "list_runners", ReadOnly = true), Description("For a system administrator: the Runners (machines) you can upgrade, whether each is online and whether an upgrade is available.")]
    public Task<object> ListRunners(CancellationToken token) => Run(() => manager.ListAsync(token));

    [McpServerTool(Name = "upgrade_runner", Destructive = false), Description("For a system administrator: upgrade one Runner to the server's current Runner image. Call it only when the person asked for the upgrade. Apps keep running. It returns at once. Do not call it again for the same Runner while an upgrade is in progress; call runner_upgrade_status every 15 seconds until the state is Reconnected, RolledBack or Unknown.")]
    public Task<object> UpgradeRunner([Description("The Runner id from list_runners")] Guid runnerId, CancellationToken token)
        => Run(() => manager.UpgradeAsync(runnerId, token));

    [McpServerTool(Name = "runner_upgrade_status", ReadOnly = true), Description("For a system administrator: how a started Runner upgrade is going: InProgress, Reconnected (done), RolledBack (the previous version runs again) or Unknown (no upgrade is running; stop asking).")]
    public Task<object> RunnerUpgradeStatus([Description("The Runner id from list_runners")] Guid runnerId, CancellationToken token)
        => Run(() => manager.StatusAsync(runnerId, token));

    private static async Task<object> Run(Func<Task<object>> action)
    {
        try { return await action(); }
        catch (McpUserException ex) { throw new McpException(ex.Message); }
    }
}

public sealed class RunnerMcpManager(
    RunnerService runners,
    RunnerUpgradeService upgrades,
    ServerMaintenanceHistory history,
    ResourceAuthorizationService authorization,
    UserContextService users,
    ApplicationDbContext db,
    IHttpContextAccessor http,
    IAuditEventService audit)
{
    public const string AdministratorsOnly = "Only a system administrator can list or upgrade Runners.";
    public const string NoConnectors = "The Claude connector has no administrator rights. Connect with an API key of a system administrator, or use the automaton CLI.";
    public const string NotFound = "Runner not found.";

    public async Task<object> ListAsync(CancellationToken token)
    {
        await RequireAdministratorAsync(token);
        var found = new List<object>();
        foreach (var runner in await runners.List(token))
            if (await authorization.CanUpdateRunnerAsync(runner.Id, token))
                found.Add(new { runner.Id, runner.Name, status = runner.Status.ToString(), upgradeAvailable = upgrades.IsUpgradeAvailable(runner) });
        return found;
    }

    public async Task<object> UpgradeAsync(Guid runnerId, CancellationToken token)
    {
        var userId = await RequireAdministratorAsync(token);
        return await RunAsync(async () =>
        {
            var started = await upgrades.StartAsync(runnerId, token);
            if (started.State != RunnerUpgradeStates.InProgress) return started; // already current: nothing was started
            await audit.WriteAsync(AuditActions.Requested, AuditEntityTypes.Runner, runnerId, "Runner upgrade requested through MCP",
                new { runnerId, operation = "runner-upgrade" }, cancellationToken: CancellationToken.None);
            var email = await db.Users.Where(user => user.Id == userId).Select(user => user.Email).SingleOrDefaultAsync(CancellationToken.None);
            await history.RecordUpgradeStartedAsync(runnerId, email ?? userId.ToString(), DateTimeOffset.UtcNow, CancellationToken.None);
            return started;
        });
    }

    public async Task<object> StatusAsync(Guid runnerId, CancellationToken token)
    {
        await RequireAdministratorAsync(token);
        return await RunAsync(() => upgrades.StatusAsync(runnerId, token));
    }

    private async Task<Guid> RequireAdministratorAsync(CancellationToken token)
    {
        if (ApiKeyAuthenticationHandler.IsMcpConnector(http.HttpContext?.User)) throw new McpUserException(NoConnectors);
        var userId = users.GetUserId();
        return await authorization.IsSystemAdministratorAsync(userId, token) ? userId : throw new McpUserException(AdministratorsOnly);
    }

    private static async Task<object> RunAsync(Func<Task<RunnerUpgradeStatus>> action)
    {
        try { return await action(); }
        catch (UnauthorizedAccessException) { throw new McpUserException(NotFound); }
        catch (InvalidOperationException ex) { throw new McpUserException(ex.Message); }
    }
}
