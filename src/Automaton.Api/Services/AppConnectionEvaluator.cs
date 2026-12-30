using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services;

public sealed record AppConnectionEvaluation(ApplicationOfferDeclaration? Offer, IReadOnlyList<string> Rules, IReadOnlyList<string> Allowed,
    IReadOnlyList<string> Waiting, bool NeedsAdministrator, string Owner, string Audience, string? Fingerprint)
{
    public IReadOnlyList<string> ApprovalAllows => Waiting.Count > 0 ? [.. Rules.Where(rule => Allowed.Contains(rule) || Waiting.Contains(rule))] : Rules;
    public IReadOnlyList<string> Declined => [.. Rules.Except(Allowed).Except(Waiting)];
}

public sealed record AppConnectionGrant(AppConnection Row, WebApp? Provider, IReadOnlyList<string> Allowed);

public static class AppConnectionToken
{
    public static string Create() => "acn_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

public sealed class AppConnectionEvaluator(ApplicationDbContext db)
{
    private static readonly TimeSpan UseIsCountedEvery = TimeSpan.FromMinutes(1);

    /// <summary>What the holder of this token may do now; null when the token does not belong to the connection.</summary>
    public async Task<AppConnectionGrant?> FindAsync(Guid connectionId, string tokenHash, CancellationToken token)
    {
        var row = await db.AppConnections.AsNoTracking().SingleOrDefaultAsync(row => row.Id == connectionId, token);
        if (row?.TokenHash is null || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(row.TokenHash), Encoding.ASCII.GetBytes(tokenHash)))
            return null;
        var app = await ExistingAsync(row.AppId, token);
        var provider = await ExistingAsync(row.ProviderAppId, token);
        if (app is null || provider is null || !IsActive(app)
            || Contract(app).Connections?.FirstOrDefault(item => item.Name == row.Name) is not { } declared) return new(row, provider, []);
        return new(row, provider, (await EvaluateAsync(app, declared, row, provider, token)).Allowed);
    }

    public async Task MarkUsedAsync(AppConnection row, CancellationToken token)
    {
        if (row.LastUsedAtUtc > DateTime.UtcNow - UseIsCountedEvery) return;
        db.AppConnections.Attach(row);
        row.LastUsedAtUtc = DateTime.UtcNow;
        try { await db.SaveChangesAsync(token); }
        catch (DbUpdateException) { db.Entry(row).State = EntityState.Detached; }
    }

    public static bool IsActive(WebApp app) => app.AccessStatus == AppAccessStatuses.Active && !app.IsPaused;

    private Task<WebApp?> ExistingAsync(Guid appId, CancellationToken token)
        => db.WebApps.AsNoTracking().SingleOrDefaultAsync(app => app.Id == appId && app.DeletionClaimId == null, token);

    public async Task<AppConnectionEvaluation> EvaluateAsync(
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

    public Task<bool> NeedsAdministratorAsync(WebApp provider, ApplicationOfferDeclaration offer, CancellationToken token)
        => NeedsAdministratorAsync(provider, offer, [], token);

    private async Task<bool> NeedsAdministratorAsync(WebApp provider, ApplicationOfferDeclaration offer, HashSet<Guid> seen, CancellationToken token)
    {
        if (offer.Sensitive || offer.Allow.Any(rule => provider.SensitiveOfferPaths.Any(path =>
            path == AppConnectionDeclarations.EveryPath || ApplicationConnections.PathsOverlap(path, rule.Path)))) return true;
        if (await db.AppPermissionApprovals.AnyAsync(approval => approval.AppId == provider.Id && approval.ProtectedKey != null, token)) return true;
        if (await db.AppDataGrants.AnyAsync(grant => grant.GranteeAppId == provider.Id, token)) return true;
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

    public async Task<string> AudienceAsync(WebApp app, CancellationToken token)
        => app.IsPublished && app.RuntimeVisibility == AppRuntimeVisibilities.Public || Contract(app).OpenPaths is { Count: > 0 } ? AppSharingAudiences.Internet
            : app.SharedWithServer ? AppSharingAudiences.Server
            : app.SharedWithProjectId is not null ? AppSharingAudiences.Team
            : await db.AppShares.AnyAsync(share => share.WebAppId == app.Id, token) ? AppSharingAudiences.People : AppSharingAudiences.OnlyMe;

    private async Task<string> OwnerKeyAsync(WebApp app, CancellationToken token)
        => app.ProjectId is { } project ? $"project:{project:N}"
            : "person:" + await db.WebAppUsers.Where(link => link.WebAppId == app.Id).OrderBy(link => link.UserId)
                .Select(link => link.UserId.ToString()).FirstOrDefaultAsync(token);

    internal static ApplicationOfferDeclaration? OfferOf(WebApp app, string name)
        => Contract(app).Offers?.FirstOrDefault(offer => offer.Name == name);

    internal static ApplicationContract Contract(WebApp app)
    {
        try { return ApplicationContractSerialization.Deserialize(app.ApplicationContractJson); }
        catch (Exception error) when (error is InvalidOperationException or JsonException) { return new(); }
    }
}
