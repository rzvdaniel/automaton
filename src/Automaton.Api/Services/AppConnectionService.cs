using System.Security.Cryptography;
using System.Text;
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

public sealed record AppConnectionView(
    string Name, string Status, AppConnectionParty App, AppConnectionParty? Provider, string WantedApp, string Offer,
    string? Summary, string? Cannot, IReadOnlyList<string> Allowed, IReadOnlyList<string> Waiting, IReadOnlyList<string> Declined,
    IReadOnlyList<string> ApprovalAllows, bool NeedsAdministrator,
    IReadOnlyList<string> AlsoUses, IReadOnlyList<AppConnectionChoice> Choices, string? Fingerprint, DateTime? DecidedAtUtc);

public sealed record AppConnectionsState(IReadOnlyList<AppConnectionView> CanUse, IReadOnlyList<AppConnectionView> UsedBy);

public sealed class AppConnectionService(
    ApplicationDbContext db,
    ResourceAuthorizationService authorization,
    UserContextService user,
    IAuditEventService audit)
{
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
        foreach (var app in await db.WebApps.AsNoTracking().Where(app => app.DeletionClaimId == null
            && app.ApplicationContractJson.Contains("\"connections\":") && !app.ApplicationContractJson.Contains("\"connections\": []")).OrderBy(app => app.Name).ToListAsync(token))
        {
            var managesAsking = administrator || await authorization.CanUpdateAppAsync(app.Id, token);
            foreach (var view in await CanUseAsync(app, token))
                if (view.Status == AppConnectionStatuses.ChooseApp ? managesAsking
                    : view.Waiting.Count > 0 && (administrator
                        || !view.NeedsAdministrator && await authorization.CanUpdateAppAsync(view.Provider!.Id, token)))
                    found.Add(view);
        }
        return found;
    }

    public async Task ChooseAsync(Guid appId, string name, Guid providerAppId, CancellationToken token)
    {
        var app = await LoadAsync(appId, token);
        if (!await MayManageAsync(appId, token)) throw new UnauthorizedAccessException("Only the people who manage an app can choose which app it uses.");
        var declared = Declared(app, name);
        if (providerAppId == appId) throw new InvalidOperationException("An app cannot connect to itself.");
        var provider = await db.WebApps.AsNoTracking().SingleOrDefaultAsync(item => item.Id == providerAppId && item.DeletionClaimId == null, token);
        if (provider is null || !await authorization.CanUseAppRuntimeAsync(providerAppId, user.GetUserId(), token)) throw new KeyNotFoundException("App not found.");
        if (OfferOf(provider, declared.Offer) is null) throw new InvalidOperationException($"{provider.Name} does not offer '{declared.Offer}'.");

        var row = await db.AppConnections.SingleOrDefaultAsync(row => row.AppId == appId && row.Name == name, token);
        if (row?.ProviderAppId == providerAppId) return;
        if (row is not null) db.AppConnections.Remove(row);
        db.AppConnections.Add(new AppConnection
        {
            Id = Guid.NewGuid(), AppId = appId, Name = name, ProviderAppId = providerAppId, ChosenByUserId = user.GetUserId(),
            CreatedAtUtc = DateTime.UtcNow, Revision = Guid.NewGuid()
        });
        await SaveAsync(token);
        await RecordAsync(AuditActions.Requested, AuditEventTypes.AppConnectionRequested, $"'{app.Name}' asks to use '{provider.Name}': {declared.Offer}", app, provider, declared.Offer, []);
    }

    public async Task DecideAsync(Guid appId, string name, bool approved, string? fingerprint, CancellationToken token)
    {
        var (app, row, provider) = await LoadConnectionAsync(appId, name, token);
        var administrator = await IsAdministratorAsync(token);
        if (!administrator && !await authorization.CanUpdateAppAsync(provider.Id, token))
            throw new UnauthorizedAccessException("Only the people who manage the app that is used can decide this.");
        var state = await EvaluateAsync(app, Declared(app, name), row, provider, token);
        if (state.Offer is null) throw new InvalidOperationException($"{provider.Name} no longer offers this.");
        if (approved && state.NeedsAdministrator && !administrator)
            throw new UnauthorizedAccessException("Only a system administrator can approve this.");
        if (fingerprint != state.Fingerprint) throw new AppConnectionChangedException();

        if (approved)
        {
            (row.ApprovedRules, row.DeclinedRules) = ([.. state.ApprovalAllows], [.. state.Rules.Except(state.ApprovalAllows)]);
            (row.ApprovedAsSensitive, row.ApprovedOwner, row.ApprovedAudience) = (state.NeedsAdministrator, state.Owner, state.Audience);
        }
        else (row.ApprovedRules, row.DeclinedRules) = ([.. state.Allowed], [.. state.Rules.Except(state.Allowed)]);
        row.Offer = state.Offer.Name;
        (row.DecidedByUserId, row.DecidedAtUtc, row.Revision) = (user.GetUserId(), DateTime.UtcNow, Guid.NewGuid());
        await SaveAsync(token);
        await RecordAsync(approved ? AuditActions.Approved : AuditActions.Rejected,
            approved ? AuditEventTypes.AppConnectionApproved : AuditEventTypes.AppConnectionRejected,
            $"{(approved ? "Approved" : "Rejected")}: '{app.Name}' uses '{provider.Name}': {state.Offer.Name}", app, provider, state.Offer.Name,
            approved ? row.ApprovedRules : row.DeclinedRules);
    }

    public async Task RemoveAsync(Guid appId, string name, CancellationToken token)
    {
        var (app, row, provider) = await LoadConnectionAsync(appId, name, token);
        if (!await MayManageAsync(appId, token) && !await authorization.CanUpdateAppAsync(provider.Id, token))
            throw new UnauthorizedAccessException("Only the people who manage one of the two apps can remove this.");
        db.AppConnections.Remove(row);
        await SaveAsync(token);
        await RecordAsync(AuditActions.Removed, AuditEventTypes.AppConnectionRemoved, $"Removed: '{app.Name}' uses '{provider.Name}'", app, provider, row.Offer, row.ApprovedRules);
    }

    private sealed record Evaluation(ApplicationOfferDeclaration? Offer, IReadOnlyList<string> Rules, IReadOnlyList<string> Allowed,
        IReadOnlyList<string> Waiting, bool NeedsAdministrator, string Owner, string Audience, string? Fingerprint)
    {
        public IReadOnlyList<string> ApprovalAllows => Waiting.Count > 0 ? [.. Rules.Where(rule => Allowed.Contains(rule) || Waiting.Contains(rule))] : Rules;
        public IReadOnlyList<string> Declined => [.. Rules.Except(Allowed).Except(Waiting)];
    }


    private async Task<Evaluation> EvaluateAsync(
        WebApp app, ApplicationConnectionDeclaration declared, AppConnection row, WebApp provider, CancellationToken token)
    {
        var (owner, audience) = (await OwnerKeyAsync(app, token), await AudienceAsync(app, token));
        if (OfferOf(provider, declared.Offer) is not { } offer) return new(null, [], [], [], false, owner, audience, null);
        var rules = ApplicationConnections.Rules(offer);
        var needsAdministrator = await NeedsAdministratorAsync(provider, offer, [], token);
        var decided = row.Offer == offer.Name;
        var stands = decided && row.ApprovedOwner == owner
            && (!needsAdministrator || row.ApprovedAsSensitive && !IsWider(audience, row.ApprovedAudience));
        var allowed = stands ? rules.Intersect(row.ApprovedRules).ToArray() : [];
        var waiting = rules.Except(allowed).Except(decided ? row.DeclinedRules : []).ToArray();
        var shown = JsonSerializer.Serialize(new object?[]
        {
            app.Id, app.Name, row.Name, row.Revision, provider.Id, provider.Name, offer.Name, offer.Summary, offer.Cannot, rules, needsAdministrator, owner, audience
        });
        return new(offer, rules, allowed, waiting, needsAdministrator, owner, audience,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(shown))));
    }

    private async Task<bool> NeedsAdministratorAsync(WebApp provider, ApplicationOfferDeclaration offer, HashSet<Guid> seen, CancellationToken token)
    {
        if (offer.Sensitive || offer.Allow.Any(rule => provider.SensitiveOfferPaths.Any(path =>
            path == AppConnectionDeclarations.EveryPath || ApplicationConnections.PathsOverlap(path, rule.Path)))) return true;
        if (await db.AppPermissionApprovals.AnyAsync(approval => approval.AppId == provider.Id && approval.ProtectedKey != null, token)) return true;
        if (!seen.Add(provider.Id)) return false;
        foreach (var row in await db.AppConnections.AsNoTracking().Where(row => row.AppId == provider.Id && row.Offer != null).ToListAsync(token))
        {
            if (row.ApprovedRules.Count == 0) continue;
            var next = await db.WebApps.AsNoTracking().SingleOrDefaultAsync(item => item.Id == row.ProviderAppId, token);
            if (next is not null && OfferOf(next, row.Offer!) is { } used && await NeedsAdministratorAsync(next, used, seen, token)) return true;
        }
        return false;
    }

    private static bool IsWider(string now, string? approved) => Rank(now) >= 1 && Rank(now) > Rank(approved);

    private static int Rank(string? audience) => audience switch
    {
        AppSharingAudiences.Internet => 2,
        AppSharingAudiences.Server => 1,
        _ => 0
    };

    private async Task<List<AppConnectionView>> CanUseAsync(WebApp app, CancellationToken token)
    {
        var views = new List<AppConnectionView>();
        var declarations = Contract(app).Connections ?? [];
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
                : View(declared, row!, self, await PartyAsync(provider, token), await EvaluateAsync(app, declared, row!, provider, token), used));
        }
        return views;
    }

    private async Task<AppConnectionView?> UsedByViewAsync(AppConnection row, CancellationToken token)
    {
        var app = await db.WebApps.AsNoTracking().SingleOrDefaultAsync(item => item.Id == row.AppId && item.DeletionClaimId == null, token);
        if (app is null || Contract(app).Connections?.FirstOrDefault(item => item.Name == row.Name) is not { } declared) return null;
        var provider = await LoadAsync(row.ProviderAppId, token);
        return View(declared, row, await PartyAsync(app, token), await PartyAsync(provider, token),
            await EvaluateAsync(app, declared, row, provider, token), await UsedNamesAsync(app.Id, token));
    }

    private static AppConnectionView View(ApplicationConnectionDeclaration declared, AppConnection row, AppConnectionParty app,
        AppConnectionParty provider, Evaluation state, IReadOnlyList<string> used)
    {
        var status = state switch
        {
            { Offer: null } => AppConnectionStatuses.OfferMissing,
            { Allowed.Count: > 0 } => AppConnectionStatuses.Approved,
            { Waiting.Count: > 0 } => AppConnectionStatuses.Waiting,
            _ => AppConnectionStatuses.Rejected
        };
        return new(declared.Name, status, app, provider, declared.App, declared.Offer, state.Offer?.Summary, state.Offer?.Cannot, state.Allowed,
            state.Waiting, state.Declined, state.ApprovalAllows, state.NeedsAdministrator, used.Where(name => name != provider.Name).ToArray(), [], state.Fingerprint, row.DecidedAtUtc);
    }

    private async Task<IReadOnlyList<string>> UsedNamesAsync(Guid appId, CancellationToken token)
        => (await db.AppConnections.AsNoTracking().Where(row => row.AppId == appId && row.Offer != null)
            .Join(db.WebApps, row => row.ProviderAppId, item => item.Id, (row, item) => new { row.ApprovedRules, item.Name }).ToListAsync(token))
            .Where(item => item.ApprovedRules.Count > 0).Select(item => item.Name).Distinct().Order().ToArray();

    private async Task<IReadOnlyList<AppConnectionChoice>> ChoicesAsync(Guid appId, ApplicationConnectionDeclaration declared, CancellationToken token)
    {
        var choices = new List<AppConnectionChoice>();
        foreach (var item in await db.WebApps.AsNoTracking().Where(item => item.Id != appId && item.DeletionClaimId == null
            && item.ApplicationContractJson.Contains("\"offers\":") && !item.ApplicationContractJson.Contains("\"offers\": []")).OrderBy(item => item.Name).ToListAsync(token))
            if (OfferOf(item, declared.Offer) is not null && await authorization.CanUseAppRuntimeAsync(item.Id, user.GetUserId(), token))
                choices.Add(new(item.Id, item.Name, IsNamed(item, declared.App)));
        return choices.OrderByDescending(choice => choice.Suggested).ToArray();
    }

    private static bool IsNamed(WebApp app, string wanted)
        => string.Equals(app.InstalledFromFolder?.TrimEnd('/').Split('/')[^1], wanted, StringComparison.OrdinalIgnoreCase)
            || string.Equals(app.Name.Replace(' ', '-'), wanted, StringComparison.OrdinalIgnoreCase);

    private async Task<AppConnectionParty> PartyAsync(WebApp app, CancellationToken token)
    {
        var project = await db.Projects.Where(item => item.Id == app.ProjectId).Select(item => item.Name).FirstOrDefaultAsync(token);
        var owner = project ?? await db.WebAppUsers.Where(link => link.WebAppId == app.Id)
            .Join(db.Users, link => link.UserId, person => person.Id, (_, person) => person.DisplayName).OrderBy(name => name).FirstOrDefaultAsync(token);
        var source = app.InstalledFromRepo is null ? null : $"{app.InstalledFromRepo}/{app.InstalledFromFolder}".TrimEnd('/');
        return new(app.Id, app.Name, owner ?? string.Empty, source, app.PublicUrl, await AudienceAsync(app, token),
            app.AccessStatus == AppAccessStatuses.Active && !app.IsPaused);
    }

    private async Task<string> AudienceAsync(WebApp app, CancellationToken token)
        => app.IsPublished && app.RuntimeVisibility == AppRuntimeVisibilities.Public ? AppSharingAudiences.Internet
            : app.SharedWithServer ? AppSharingAudiences.Server
            : app.SharedWithProjectId is not null ? AppSharingAudiences.Team
            : await db.AppShares.AnyAsync(share => share.WebAppId == app.Id, token) ? AppSharingAudiences.People : AppSharingAudiences.OnlyMe;

    private async Task<string> OwnerKeyAsync(WebApp app, CancellationToken token)
        => app.ProjectId is { } project ? $"project:{project:N}"
            : "person:" + await db.WebAppUsers.Where(link => link.WebAppId == app.Id).OrderBy(link => link.UserId)
                .Select(link => link.UserId.ToString()).FirstOrDefaultAsync(token);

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
        => Contract(app).Connections?.FirstOrDefault(item => item.Name == name) ?? throw new KeyNotFoundException("The app does not ask for this connection.");

    private static ApplicationOfferDeclaration? OfferOf(WebApp app, string name)
        => Contract(app).Offers?.FirstOrDefault(offer => offer.Name == name);

    private static ApplicationContract Contract(WebApp app)
    {
        try { return ApplicationContractSerialization.Deserialize(app.ApplicationContractJson); }
        catch (Exception error) when (error is InvalidOperationException or JsonException) { return new(); }
    }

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
