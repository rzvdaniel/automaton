using System.Text.Json;
using Automaton.Api.Constants;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Models;
using Automaton.Api.Enums;
using Automaton.Api.Services.Interfaces;
using Automaton.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services;

public static class AppConnectionStatuses
{
    public const string ChooseApp = "choose-app";
    public const string OfferMissing = "offer-missing";
    public const string Waiting = "waiting";
    public const string Rejected = "rejected";
    public const string Approved = "approved";
}

public sealed record AppConnectionParty(Guid Id, string Name, string Owner, string? Source, string? Address, string Audience, bool Available);

public sealed record AppConnectionChoice(Guid Id, string Name, bool Suggested);

/// <summary>An app that could be used, shown before the asking app is installed.</summary>
public sealed record AppConnectionOption(Guid Id, string Name, string Owner, string? Source, bool Suggested, string? Summary, string? Cannot,
    IReadOnlyList<string> Rules, bool NeedsAdministrator, bool CanApprove, bool Yours);

public sealed record AppConnectionView(
    string Name, string Status, AppConnectionParty App, AppConnectionParty? Provider, string WantedApp, string Offer,
    string? Summary, string? Cannot, IReadOnlyList<string> Allowed, IReadOnlyList<string> Waiting, IReadOnlyList<string> Declined,
    IReadOnlyList<string> ApprovalAllows, bool NeedsAdministrator,
    IReadOnlyList<string> AlsoUses, IReadOnlyList<AppConnectionChoice> Choices, string? Fingerprint, DateTime? DecidedAtUtc, DateTime? LastUsedAtUtc = null,
    string? DecidedBy = null, bool CanApprove = false, bool CanReject = false);

public sealed record AppConnectionsState(IReadOnlyList<AppConnectionView> CanUse, IReadOnlyList<AppConnectionView> UsedBy);

public sealed class AppConnectionService(
    ApplicationDbContext db,
    ResourceAuthorizationService authorization,
    UserContextService user,
    IAuditEventService audit,
    ISecretProtector protector,
    IAppRuntimeRestarter? runtimes = null)
{
    private const int MaxNameLength = 80;
    private readonly AppConnectionEvaluator evaluator = new(db);

    private static string Shown(string? name) => PlainText.Clean(name, MaxNameLength);

    public async Task<AppConnectionsState> GetAsync(Guid appId, CancellationToken token)
    {
        var app = await LoadAsync(appId, token);
        if (!await MayManageAsync(appId, token)) throw new UnauthorizedAccessException("Only the people who manage an app can see its connections.");
        var used = new List<AppConnectionView>();
        foreach (var row in await db.AppConnections.AsNoTracking().Where(row => row.ProviderAppId == appId)
            .OrderBy(row => row.CreatedAtUtc).ToListAsync(token))
            if (await UsedByViewAsync(row, token) is { } view) used.Add(view);
        return new(await CanUseAsync(app, token), used);
    }

    public async Task<IReadOnlyList<AppConnectionView>> WaitingAsync(CancellationToken token)
    {
        var administrator = await IsAdministratorAsync(token);
        var found = new List<AppConnectionView>();
        var mine = administrator ? [] : await authorization.GetAccessibleAppsQuery().Select(app => app.Id).ToListAsync(token);
        foreach (var app in await db.WebApps.AsNoTracking().Where(app => app.DeletionClaimId == null
            && (administrator || mine.Contains(app.Id) || db.AppConnections.Any(row => row.AppId == app.Id && mine.Contains(row.ProviderAppId)))
            && app.ApplicationContractJson.Contains("\"connections\":") && !app.ApplicationContractJson.Contains("\"connections\": []")).OrderBy(app => app.Name).ToListAsync(token))
        {
            var managesAsking = administrator || await authorization.CanUpdateAppAsync(app.Id, token);
            foreach (var view in await CanUseAsync(app, token))
                if (view.Status == AppConnectionStatuses.ChooseApp ? managesAsking
                    : view.Waiting.Count > 0 && view.CanApprove)
                    found.Add(view);
        }
        return found;
    }

    public async Task<IReadOnlyList<AppConnectionOption>> OptionsAsync(string wantedApp, string offerName, CancellationToken token)
    {
        var administrator = await IsAdministratorAsync(token);
        var options = new List<AppConnectionOption>();
        foreach (var app in await OfferingAsync(Guid.Empty, offerName, token))
        {
            var offer = AppConnectionEvaluator.OfferOf(app, offerName)!;
            var party = await PartyAsync(app, token);
            var needsAdministrator = await evaluator.NeedsAdministratorAsync(app, offer, token);
            var yours = await authorization.CanUpdateAppAsync(app.Id, token);
            options.Add(new(app.Id, party.Name, party.Owner, party.Source, IsNamed(app, wantedApp), offer.Summary, offer.Cannot, ApplicationConnections.Rules(offer),
                needsAdministrator, administrator || !needsAdministrator && yours, yours));
        }
        return options.OrderByDescending(option => option.Suggested).ToArray();
    }

    public async Task ChooseAsync(Guid appId, string name, Guid providerAppId, CancellationToken token)
    {
        var app = await LoadAsync(appId, token);
        if (!await MayManageAsync(appId, token)) throw new UnauthorizedAccessException("Only the people who manage an app can choose which app it uses.");
        var declared = Declared(app, name);
        if (providerAppId == appId) throw new InvalidOperationException("An app cannot connect to itself.");
        var provider = await db.WebApps.AsNoTracking().SingleOrDefaultAsync(item => item.Id == providerAppId && item.DeletionClaimId == null, token);
        if (provider is null || !await authorization.CanUseAppRuntimeAsync(providerAppId, user.GetUserId(), token)) throw new KeyNotFoundException("App not found.");
        if (AppConnectionEvaluator.OfferOf(provider, declared.Offer) is null) throw new InvalidOperationException($"{provider.Name} does not offer '{declared.Offer}'.");

        var row = await db.AppConnections.SingleOrDefaultAsync(row => row.AppId == appId && row.Name == name, token);
        if (row?.ProviderAppId == providerAppId)
        {
            if (row.TokenHash is null) await RenewTokenAsync(appId, name, token);
            return;
        }
        if (row is not null) db.AppConnections.Remove(row);
        var chosen = new AppConnection
        {
            Id = Guid.NewGuid(), AppId = appId, Name = name, ProviderAppId = providerAppId, ChosenByUserId = user.GetUserId(),
            CreatedAtUtc = DateTime.UtcNow, Revision = Guid.NewGuid()
        };
        GiveToken(chosen);
        db.AppConnections.Add(chosen);
        await SaveAsync(token);
        await RecordAsync(AuditActions.Requested, AuditEventTypes.AppConnectionRequested, $"'{Shown(app.Name)}' asks to use '{Shown(provider.Name)}': {declared.Offer}", app, provider, declared.Offer, []);
        await RestartAsync(appId);
    }

    public async Task RenewTokenAsync(Guid appId, string name, CancellationToken token)
    {
        var (app, row, provider) = await LoadConnectionAsync(appId, name, token);
        if (!await MayManageAsync(appId, token)) throw new UnauthorizedAccessException("Only the people who manage an app can renew its token.");
        GiveToken(row);
        await SaveAsync(token);
        await RecordAsync(AuditActions.Updated, AuditEventTypes.AppConnectionTokenRenewed, $"New token: '{Shown(app.Name)}' uses '{Shown(provider.Name)}'", app, provider, row.Offer, []);
        await RestartAsync(appId);
    }

    private void GiveToken(AppConnection row)
    {
        var value = AppConnectionToken.Create();
        (row.TokenHash, row.ProtectedToken) = (AppConnectionToken.Hash(value), protector.Protect(value));
    }

    private Task RestartAsync(Guid appId) => runtimes?.RestartRunningAsync(appId, CancellationToken.None) ?? Task.CompletedTask;

    public async Task DecideAsync(Guid appId, string name, bool approved, string? fingerprint, CancellationToken token)
    {
        var (app, row, provider) = await LoadConnectionAsync(appId, name, token);
        var administrator = await IsAdministratorAsync(token);
        if (!administrator && !await authorization.CanUpdateAppAsync(provider.Id, token))
            throw new UnauthorizedAccessException("Only the people who manage the app that is used can decide this.");
        var state = await evaluator.EvaluateAsync(app, Declared(app, name), row, provider, token);
        if (state.Offer is null) throw new InvalidOperationException($"{provider.Name} no longer offers this.");
        if (approved && state.NeedsAdministrator && !administrator)
            throw new UnauthorizedAccessException("Only a system administrator can approve this.");
        if (fingerprint != state.Fingerprint) throw new AppConnectionChangedException();

        Apply(row, state, state.Offer.Name, approved, user.GetUserId());
        await SaveAsync(token);
        await RecordAsync(approved ? AuditActions.Approved : AuditActions.Rejected,
            approved ? AuditEventTypes.AppConnectionApproved : AuditEventTypes.AppConnectionRejected,
            $"{(approved ? "Approved" : "Rejected")}: '{Shown(app.Name)}' uses '{Shown(provider.Name)}': {state.Offer.Name}", app, provider, state.Offer.Name,
            approved ? row.ApprovedRules : row.DeclinedRules);
    }

    private static void Apply(AppConnection row, AppConnectionEvaluation state, string offer, bool approved, Guid person)
    {
        if (approved)
        {
            (row.ApprovedRules, row.DeclinedRules) = ([.. state.ApprovalAllows], [.. state.Rules.Except(state.ApprovalAllows)]);
            (row.ApprovedAsSensitive, row.ApprovedOwner, row.ApprovedAudience) = (state.NeedsAdministrator, state.Owner, state.Audience);
        }
        else (row.ApprovedRules, row.DeclinedRules) = ([.. state.Allowed], [.. state.Rules.Except(state.Allowed)]);
        row.Offer = offer;
        // Rejecting only the new part leaves the earlier approval, and when and by whom it was given, as it was.
        if (approved || row.ApprovedRules.Count == 0) (row.DecidedByUserId, row.DecidedAtUtc) = (person, DateTime.UtcNow);
        row.Revision = Guid.NewGuid();
    }

    public async Task RemoveAsync(Guid appId, string name, CancellationToken token)
    {
        var (app, row, provider) = await LoadConnectionAsync(appId, name, token);
        if (!await MayManageAsync(appId, token) && !await authorization.CanUpdateAppAsync(provider.Id, token))
            throw new UnauthorizedAccessException("Only the people who manage one of the two apps can remove this.");
        db.AppConnections.Remove(row);
        await SaveAsync(token);
        await RecordAsync(AuditActions.Removed, AuditEventTypes.AppConnectionRemoved, $"Removed: '{Shown(app.Name)}' uses '{Shown(provider.Name)}'", app, provider, row.Offer, row.ApprovedRules);
    }

    private async Task<List<AppConnectionView>> CanUseAsync(WebApp app, CancellationToken token)
    {
        var views = new List<AppConnectionView>();
        var declarations = AppConnectionEvaluator.Contract(app).Connections ?? [];
        if (declarations.Count == 0) return views;
        var rows = await db.AppConnections.AsNoTracking().Where(row => row.AppId == app.Id).ToDictionaryAsync(row => row.Name, token);
        var self = await PartyAsync(app, token);
        var used = await UsedNamesAsync(app.Id, token);
        foreach (var declared in declarations)
        {
            var row = rows.GetValueOrDefault(declared.Name);
            var provider = row is null ? null
                : await db.WebApps.AsNoTracking().SingleOrDefaultAsync(item => item.Id == row.ProviderAppId && item.DeletionClaimId == null, token);
            views.Add(provider is null
                ? new(declared.Name, AppConnectionStatuses.ChooseApp, self, null, declared.App, declared.Offer, null, null, [], [], [], [], false,
                    used, await ChoicesAsync(app.Id, declared, token), null, null)
                : await ViewAsync(declared, row!, self, await PartyAsync(provider, token), await evaluator.EvaluateAsync(app, declared, row!, provider, token), used, token));
        }
        return views;
    }

    private async Task<AppConnectionView?> UsedByViewAsync(AppConnection row, CancellationToken token)
    {
        var app = await db.WebApps.AsNoTracking().SingleOrDefaultAsync(item => item.Id == row.AppId && item.DeletionClaimId == null, token);
        if (app is null || AppConnectionEvaluator.Contract(app).Connections?.FirstOrDefault(item => item.Name == row.Name) is not { } declared) return null;
        var provider = await LoadAsync(row.ProviderAppId, token);
        return await ViewAsync(declared, row, await PartyAsync(app, token), await PartyAsync(provider, token),
            await evaluator.EvaluateAsync(app, declared, row, provider, token), await UsedNamesAsync(app.Id, token), token);
    }

    private async Task<AppConnectionView> ViewAsync(ApplicationConnectionDeclaration declared, AppConnection row, AppConnectionParty app,
        AppConnectionParty provider, AppConnectionEvaluation state, IReadOnlyList<string> used, CancellationToken token)
    {
        var administrator = await IsAdministratorAsync(token);
        var decides = state.Offer is not null && (administrator || await authorization.CanUpdateAppAsync(provider.Id, token));
        var decidedBy = row.DecidedByUserId is { } person ? await db.Users.Where(item => item.Id == person)
            .Select(item => string.IsNullOrEmpty(item.DisplayName) ? item.Name : item.DisplayName).FirstOrDefaultAsync(token) : null;
        var status = state switch
        {
            { Offer: null } => AppConnectionStatuses.OfferMissing,
            { Allowed.Count: > 0 } => AppConnectionStatuses.Approved,
            { Waiting.Count: > 0 } => AppConnectionStatuses.Waiting,
            _ => AppConnectionStatuses.Rejected
        };
        return new(declared.Name, status, app, provider, declared.App, declared.Offer, state.Offer?.Summary, state.Offer?.Cannot, state.Allowed,
            state.Waiting, state.Declined, state.ApprovalAllows, state.NeedsAdministrator, used.Where(name => name != provider.Name).ToArray(), [], state.Fingerprint, row.DecidedAtUtc, row.LastUsedAtUtc,
            decidedBy is null ? null : Shown(decidedBy), decides && (administrator || !state.NeedsAdministrator), decides);
    }

    private async Task<IReadOnlyList<string>> UsedNamesAsync(Guid appId, CancellationToken token)
        => (await db.AppConnections.AsNoTracking().Where(row => row.AppId == appId && row.Offer != null)
            .Join(db.WebApps, row => row.ProviderAppId, item => item.Id, (row, item) => new { row.ApprovedRules, item.Name }).ToListAsync(token))
            .Where(item => item.ApprovedRules.Count > 0).Select(item => Shown(item.Name)).Distinct().Order().ToArray();

    private async Task<IReadOnlyList<AppConnectionChoice>> ChoicesAsync(Guid appId, ApplicationConnectionDeclaration declared, CancellationToken token)
        => (await OfferingAsync(appId, declared.Offer, token)).Select(item => new AppConnectionChoice(item.Id, Shown(item.Name), IsNamed(item, declared.App)))
            .OrderByDescending(choice => choice.Suggested).ToArray();

    /// <summary>The apps with this offer that the person can open.</summary>
    private async Task<List<WebApp>> OfferingAsync(Guid exceptAppId, string offerName, CancellationToken token)
    {
        var found = new List<WebApp>();
        foreach (var item in await db.WebApps.AsNoTracking().Where(item => item.Id != exceptAppId && item.DeletionClaimId == null
            && item.ApplicationContractJson.Contains("\"offers\":") && !item.ApplicationContractJson.Contains("\"offers\": []")).OrderBy(item => item.Name).ToListAsync(token))
            if (AppConnectionEvaluator.OfferOf(item, offerName) is not null && await authorization.CanUseAppRuntimeAsync(item.Id, user.GetUserId(), token))
                found.Add(item);
        return found;
    }

    private static bool IsNamed(WebApp app, string wanted)
        => string.Equals(app.InstalledFromFolder?.TrimEnd('/').Split('/')[^1], wanted, StringComparison.OrdinalIgnoreCase)
            || string.Equals(app.Name.Replace(' ', '-'), wanted, StringComparison.OrdinalIgnoreCase);

    private async Task<AppConnectionParty> PartyAsync(WebApp app, CancellationToken token)
    {
        var project = await db.Projects.Where(item => item.Id == app.ProjectId).Select(item => item.Name).FirstOrDefaultAsync(token);
        var owner = project ?? await db.WebAppUsers.Where(link => link.WebAppId == app.Id)
            .Join(db.Users, link => link.UserId, person => person.Id, (_, person) => string.IsNullOrEmpty(person.DisplayName) ? person.Name : person.DisplayName).OrderBy(name => name).FirstOrDefaultAsync(token);
        var source = app.InstalledFromRepo is null ? null : $"{app.InstalledFromRepo}/{app.InstalledFromFolder}".TrimEnd('/');
        return new(app.Id, Shown(app.Name), Shown(owner), source, app.PublicUrl, await evaluator.AudienceAsync(app, token),
            app.AccessStatus == AppAccessStatuses.Active && !app.IsPaused);
    }

    private async Task<(WebApp App, AppConnection Row, WebApp Provider)> LoadConnectionAsync(Guid appId, string name, CancellationToken token)
    {
        var row = await db.AppConnections.SingleOrDefaultAsync(row => row.AppId == appId && row.Name == name, token)
            ?? throw new KeyNotFoundException("Connection not found.");
        if (!await MayManageAsync(appId, token) && !await authorization.CanUpdateAppAsync(row.ProviderAppId, token)) throw new KeyNotFoundException("Connection not found.");
        return (await LoadAsync(appId, token), row, await LoadAsync(row.ProviderAppId, token));
    }

    private async Task<WebApp> LoadAsync(Guid appId, CancellationToken token)
        => await db.WebApps.AsNoTracking().SingleOrDefaultAsync(app => app.Id == appId && app.DeletionClaimId == null, token)
            ?? throw new KeyNotFoundException("App not found.");

    private async Task<bool> MayManageAsync(Guid appId, CancellationToken token)
        => await authorization.CanUpdateAppAsync(appId, token) || await IsAdministratorAsync(token);

    private Task<bool> IsAdministratorAsync(CancellationToken token) => authorization.IsSystemAdministratorAsync(user.GetUserId(), token);

    private static ApplicationConnectionDeclaration Declared(WebApp app, string name)
        => AppConnectionEvaluator.Contract(app).Connections?.FirstOrDefault(item => item.Name == name) ?? throw new KeyNotFoundException("The app does not ask for this connection.");

    private async Task SaveAsync(CancellationToken token)
    {
        try { await db.SaveChangesAsync(token); }
        catch (DbUpdateException) { throw new AppConnectionChangedException(); }
    }

    private Task RecordAsync(string action, string eventType, string message, WebApp app, WebApp provider, string? offer, IReadOnlyList<string> rules)
        => audit.WriteAsync(new AuditEventWriteRequest
        {
            Action = action, EntityType = AuditEntityTypes.AppConnection, EntityId = app.Id, EventType = eventType, Message = message,
            Metadata = new { AppId = app.Id, ProviderAppId = provider.Id, Offer = offer, Rules = rules }
        }, CancellationToken.None);
}

public sealed class AppConnectionChangedException()
    : Exception("The connection changed in the meantime. Look at it again, then decide.");
