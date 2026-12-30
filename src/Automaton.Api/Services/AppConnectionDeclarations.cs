using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services;

internal static class AppConnectionDeclarations
{
    internal const string EveryPath = "*";
    private const int MaxRememberedPaths = 500;

    public static async Task ApplyAsync(ApplicationDbContext db, WebApp app, ApplicationContract contract, CancellationToken token)
    {
        var declared = (contract.Connections ?? []).Select(connection => connection.Name).ToList();
        db.AppConnections.RemoveRange(await db.AppConnections
            .Where(row => row.AppId == app.Id && !declared.Contains(row.Name)).ToListAsync(token));

        var paths = app.SensitiveOfferPaths
            .Union((contract.Offers ?? []).Where(offer => offer.Sensitive).SelectMany(offer => offer.Allow).Select(rule => rule.Path)).ToList();
        if (paths.Count > app.SensitiveOfferPaths.Count) app.SensitiveOfferPaths = paths.Count > MaxRememberedPaths ? [EveryPath] : paths;
    }
}
