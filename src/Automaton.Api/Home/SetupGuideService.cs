using System.Text.Json;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Api.ServerBackup;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Home;

public sealed record SetupGuideStep(string Id, string Title, string Detail, string State, bool CanSkip, string ActionLabel, string ActionPath);

public sealed record SetupGuideResponse(IReadOnlyList<SetupGuideStep> Steps, int DoneCount, int Total, bool Hidden, bool Finished);

public sealed record SetupGuideHiddenRequest(bool Hidden);

public static class SetupGuideStates
{
    public const string Open = "open", Done = "done", NotNeeded = "notNeeded";
}

/// <summary>What is left to set up on the server, worked out from what the server already knows. "Not needed" is stored for the whole server; hiding the guide for the person.</summary>
public sealed class SetupGuideService(
    ApplicationDbContext db,
    IConfiguration configuration,
    SmtpSettingsService smtp,
    BackupStorageSettings backupStorage,
    AppCatalogService catalog)
{
    public const string BackupKey = "backup-key", TwoFactor = "two-factor", Email = "email", OffSite = "off-site", People = "people", FirstApp = "first-app";
    private const string NotNeededSetting = "SetupGuide.NotNeeded";
    private static string HiddenSetting(Guid userId) => $"SetupGuide.Hidden.{userId}";

    private static readonly (string Id, string Title, string Detail, bool CanSkip, string Label, string Path)[] Definitions =
    [
        (BackupKey, "Save your backup key", "Without it, nobody can open your backups.", false, "Save key", "/setup/backup-key"),
        (TwoFactor, "Protect your account", "A stolen password could delete apps and restore backups.", false, "Set up two-factor", "/setup/two-factor"),
        (Email, "Set up email", "Invitations and password resets reach nobody without it.", true, "Set up email", "/setup/email"),
        (OffSite, "Keep a copy off this server", "If this server is lost, so are backups that live only on it.", true, "Add storage", "/setup/off-site"),
        (People, "Invite your people", "They join only by invitation. You choose what each can do.", true, "Invite people", "/setup/people"),
        (FirstApp, "Get your first app running", "Install one from the catalog, or build one with your AI.", true, "Open the catalog", "/setup/first-app")
    ];

    public static bool IsStep(string id) => Definitions.Any(item => item.Id == id);

    public static bool CanSkip(string id) => Definitions.Any(item => item.Id == id && item.CanSkip);

    public async Task<SetupGuideResponse> GetAsync(Guid userId, CancellationToken token)
    {
        var notNeeded = await ReadNotNeededAsync(token);
        var steps = new List<SetupGuideStep>();
        foreach (var item in Definitions)
        {
            var state = await IsDoneAsync(item.Id, userId, token) ? SetupGuideStates.Done
                : item.CanSkip && notNeeded.Contains(item.Id) ? SetupGuideStates.NotNeeded : SetupGuideStates.Open;
            steps.Add(new(item.Id, item.Title, item.Detail, state, item.CanSkip, item.Label, item.Path));
        }
        var settled = steps.Count(step => step.State != SetupGuideStates.Open);
        var hidden = await db.Settings.AsNoTracking().AnyAsync(setting => setting.Key == HiddenSetting(userId), token);
        return new(steps, settled, steps.Count, hidden, settled == steps.Count);
    }

    public async Task SetNotNeededAsync(string id, bool notNeeded, CancellationToken token)
    {
        var ids = await ReadNotNeededAsync(token);
        if (!(notNeeded ? ids.Add(id) : ids.Remove(id))) return;
        await WriteAsync(NotNeededSetting, JsonSerializer.Serialize(ids.Order().ToArray()), token);
    }

    public async Task SetHiddenAsync(Guid userId, bool hidden, CancellationToken token)
    {
        var key = HiddenSetting(userId);
        if (hidden) await WriteAsync(key, "1", token);
        else
        {
            db.Settings.RemoveRange(await db.Settings.Where(setting => setting.Key == key).ToListAsync(token));
            await db.SaveChangesAsync(token);
        }
    }

    private async Task<bool> IsDoneAsync(string id, Guid userId, CancellationToken token) => id switch
    {
        BackupKey => await BackupKeyKeptOffServerAsync(token),
        TwoFactor => await db.UserTwoFactors.AsNoTracking().AnyAsync(item => item.UserId == userId && item.State == UserTwoFactorState.Enabled, token),
        Email => await EmailWorksAsync(token),
        OffSite => await OffSiteConfiguredAsync(token),
        People => await db.Users.AsNoTracking().CountAsync(token) > 1,
        _ => await HasOwnAppAsync(userId, token)
    };

    private async Task<bool> BackupKeyKeptOffServerAsync(CancellationToken token)
    {
        var backup = await InstallationBackups.ReadAsync(configuration, token);
        return backup.Available && !string.IsNullOrWhiteSpace(backup.BackupRecipient) && backup.BackupKeyCommand is null;
    }

    private async Task<bool> EmailWorksAsync(CancellationToken token)
    {
        try
        {
            var summary = await smtp.GetSummaryAsync(token);
            return summary.Configured && (summary.Source == "file" || summary.TestEmailSentAt is not null || summary.VerifiedAt is not null);
        }
        catch (SmtpSettingsUnreadableException) { return false; }
    }

    private async Task<bool> OffSiteConfiguredAsync(CancellationToken token)
    {
        try { return (await backupStorage.GetSummaryAsync(token)).Configured; }
        catch (BackupStorageUnreadableException) { return false; }
    }

    private async Task<bool> HasOwnAppAsync(Guid userId, CancellationToken token)
    {
        var installedByAutomaton = new HashSet<Guid>();
        try
        {
            var response = await catalog.GetAsync(userId, false, token,
                new CatalogQuery { Source = CatalogSourceStore.OfficialId, PageSize = CatalogQuery.MaximumPageSize });
            foreach (var app in response.Apps.Where(app => ServerConsoleProvisioningService.DefaultApps.ContainsKey(app.Id) && app.InstalledAppId is { } id))
                installedByAutomaton.Add(app.InstalledAppId!.Value);
        }
        catch (Exception exception) when (exception is not OperationCanceledException) { }
        return await db.WebApps.AsNoTracking().AnyAsync(app => app.DeletionClaimId == null && !installedByAutomaton.Contains(app.Id), token);
    }

    private async Task<HashSet<string>> ReadNotNeededAsync(CancellationToken token)
    {
        var value = await db.Settings.AsNoTracking().Where(setting => setting.Key == NotNeededSetting).Select(setting => setting.Value).SingleOrDefaultAsync(token);
        try { return (value is null ? [] : JsonSerializer.Deserialize<string[]>(value) ?? []).Where(IsStep).ToHashSet(); }
        catch (JsonException) { return []; }
    }

    private async Task WriteAsync(string key, string value, CancellationToken token)
    {
        var row = await db.Settings.SingleOrDefaultAsync(setting => setting.Key == key, token);
        if (row is null) db.Settings.Add(new Setting { Key = key, Value = value, Description = "Setup guide state." });
        else
        {
            row.Value = value;
            row.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(token);
    }
}
