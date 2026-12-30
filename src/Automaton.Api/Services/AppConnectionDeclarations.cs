using Automaton.Api.Constants;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Core.Models;
using Automaton.Api.Logging;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services;

internal static class AppConnectionDeclarations
{
    internal const string EveryPath = "*";
    private const int MaxRememberedPaths = 500;

    public static async Task ApplyAsync(ApplicationDbContext db, WebApp app, ApplicationContract contract, CancellationToken token)
    {
        var declared = (contract.Connections ?? []).Select(connection => connection.Name).ToList();
        foreach (var row in await db.AppConnections.Where(row => row.AppId == app.Id && !declared.Contains(row.Name)).ToListAsync(token))
        {
            db.AppConnections.Remove(row);
            db.AuditEvents.Add(new AuditEvent
            {
                Id = Guid.NewGuid(), Category = LogCategories.Audit, Action = AuditActions.Removed, EntityType = AuditEntityTypes.AppConnection, EntityId = app.Id,
                EventType = AuditEventTypes.AppConnectionRemoved, Outcome = AuditOutcomes.Success, CreatedAtUtc = DateTime.UtcNow,
                Message = $"Removed: '{app.Name}' no longer asks for {row.Name}"
            });
        }

        var paths = app.SensitiveOfferPaths
            .Union((contract.Offers ?? []).Where(offer => offer.Sensitive).SelectMany(offer => offer.Allow).Select(rule => rule.Path)).ToList();
        if (paths.Count > app.SensitiveOfferPaths.Count) app.SensitiveOfferPaths = paths.Count > MaxRememberedPaths ? [EveryPath] : paths;
    }
}
