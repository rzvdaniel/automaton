using Automaton.Api.Config;
using Automaton.Api.Data;
using Automaton.Core.Models;
using Automaton.Api.Models;
using Automaton.Api.ServerHealth;
using Automaton.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Automaton.Api.Home;

/// <summary>Works out the Needs-you cards from existing state. A card exists only while its task is open.</summary>
public class HomeNeedsYouService(
    ApplicationDbContext db,
    IConfiguration configuration,
    SmtpSettingsService smtpSettings,
    AdminAppDirectoryService appDirectory,
    AppCatalogService catalog,
    LatestReleaseClient releases,
    IOptions<HostedRunnerOptions> runnerOptions)
{
    private static readonly string[] FailedActionStatuses = ["Failed", "TimedOut", "Lost", "RunnerUnavailable"];

    public virtual async Task<List<HomeCard>> ServerCardsAsync(Guid userId, CancellationToken token)
    {
        var cards = new List<HomeCard>();
        if (!await db.Runners.AnyAsync(runner => runner.DeletionRequestedAtUtc == null, token))
            cards.Add(new(HomeCardKeys.NoRunner, HomeCardKeys.NoRunner, "warn", "Add a Runner",
                "No Runner is connected, so apps have nowhere to run.", "Add a Runner", "/server", false));
        if (await ServerUpdateAsync(token) is { } update) cards.Add(update);
        if (await RunnerUpdatesAsync(token) is { } runnerUpdate) cards.Add(runnerUpdate);
        if (await GatewayCardAsync(token) is { } gateway) cards.Add(gateway);
        cards.AddRange(await DiskCardsAsync(token));
        var waiting = await appDirectory.WaitingByAppAsync(token);
        if (waiting.Count > 0)
            cards.Add(new(HomeCardKeys.PermissionRequests, HomeCardKeys.PermissionRequests, "warn",
                waiting.Count == 1 ? "An app asks for permissions" : $"{waiting.Count} apps ask for permissions",
                "Apps wait for an administrator to approve or reject what they requested.", "Review requests",
                "/admin/permission-requests", false));
        if (!BackupRecent(await InstallationBackups.ReadAsync(configuration, token)))
            cards.Add(new(HomeCardKeys.NoBackup, HomeCardKeys.NoBackup, "info", "Back up this server",
                "No recent successful backup was found.", "Open backups", "/admin/backups", true));
        if (RestoreCheckCard(await RestoreCheck.ReadAsync(configuration, token)) is { } restoreCheck) cards.Add(restoreCheck);
        cards.AddRange(await RestoredConnections.CardsAsync(db, configuration, token));
        cards.AddRange(await CatalogCardsAsync(userId, token));
        return cards;
    }

    internal static HomeCard? RestoreCheckCard(RestoreCheckStatus status)
    {
        if (!status.Enabled) return null;
        if (status.Failed)
            return new(HomeCardKeys.RestoreCheck, HomeCardKeys.RestoreCheck, "warn", "The last backup did not restore",
                status.Latest?.Message ?? "The restore check failed.", "Open backups", "/admin/backups", false);
        return status.NeverRan
            ? new(HomeCardKeys.RestoreCheck, HomeCardKeys.RestoreCheck, "info", "No backup has been proven yet",
                "The restore check has not run. It restores the latest backup into a throwaway database to prove it works.", "Open backups", "/admin/backups", false)
            : null;
    }

    /// <summary>A card for each installation readiness check that reports an error. Backups have their own card. Home only: it opens a broker connection, so notifications do not run it.</summary>
    public virtual async Task<List<HomeCard>> ReadinessCardsAsync(CancellationToken token)
    {
        try { return ReadinessCards(await InstallationReadiness.CheckAsync(db, configuration, smtpSettings, token)); }
        catch (Exception exception) when (exception is not OperationCanceledException) { return []; }
    }

    internal static List<HomeCard> ReadinessCards(IEnumerable<InstallationCheck> checks) => checks
        .Where(check => check.Status == "error" && check.Name != "Backups")
        .Select(check => new HomeCard($"{HomeCardKeys.SetupCheckPrefix}{check.Name}", HomeCardKeys.SetupCheck, "error",
            $"Check failed: {check.Name}", check.Detail, check.Name == "SMTP" ? "Open settings" : "Open server", check.Name == "SMTP" ? "/settings#email" : "/server", false)).ToList();

    /// <summary>How long after the first-Runner install the "Installed for you" note is offered.</summary>
    internal static readonly TimeSpan InstalledNoteWindow = TimeSpan.FromDays(14);

    /// <summary>The note that tells an administrator of a fresh server what was installed for them: the default apps still installed, while the install is recent.</summary>
    internal static HomeCard? InstalledForYouCard(IEnumerable<CatalogEntryDto> apps, DateTime? installedAtUtc)
    {
        if (installedAtUtc is not { } at || DateTime.UtcNow - at > InstalledNoteWindow) return null;
        var installed = apps.Where(item => ServerConsoleProvisioningService.DefaultApps.ContainsKey(item.Id)
            && item.SourceId == CatalogSourceStore.OfficialId && item.InstalledAppId is not null).ToList();
        if (installed.Count == 0) return null;
        var names = string.Join(", ", installed.Select(app => app.Name));
        return new(HomeCardKeys.InstalledForYou, HomeCardKeys.InstalledForYou, "info", $"Installed for you: {names}",
            $"{names} {(installed.Count == 1 ? "is" : "are")} ready to use. To remove one, open its Settings > Danger Zone; it is not installed again.",
            "Open", $"/apps/{installed[0].InstalledAppId}", true, installed[0].InstalledAppId);
    }

    /// <summary>One optional card per recommended official-catalog app the administrator has not installed.</summary>
    private async Task<List<HomeCard>> CatalogCardsAsync(Guid userId, CancellationToken token)
    {
        try
        {
            var response = await catalog.GetAsync(userId, false, token,
                new CatalogQuery { Source = CatalogSourceStore.OfficialId, PageSize = CatalogQuery.MaximumPageSize });
            if (response.Unavailable) return [];
            var cards = RecommendedCards(response.Apps);
            var installedAt = await db.Settings.AsNoTracking().Where(setting => setting.Key == EssentialCatalogBootstrapService.CompletionKey)
                .Select(setting => (DateTime?)setting.UpdatedAt).FirstOrDefaultAsync(token);
            if (InstalledForYouCard(response.Apps, installedAt) is { } note) cards.Insert(0, note);
            return cards;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return [];
        }
    }

    /// <summary>Recommended official-catalog apps that are not installed yet and run on this server.</summary>
    public static List<HomeCard> RecommendedCards(IEnumerable<CatalogEntryDto> apps) => apps
        .Where(app => app.Recommended && app.SourceId == CatalogSourceStore.OfficialId && app.InstalledAppId is null && !app.RequiresNewerServer)
        .OrderBy(app => app.RecommendedOrder ?? int.MaxValue)
        .Select(app => new HomeCard($"{HomeCardKeys.RecommendedPrefix}{app.Id}", HomeCardKeys.RecommendedApp, "info", $"Install {app.Name}",
            app.Summary, "Install", "/apps/catalog", true, null, app.Id)).ToList();

    /// <summary>Failed apps and apps whose Runner is offline, for apps the person can change.</summary>
    public static IEnumerable<HomeCard> AppCards(IEnumerable<Models.AppListItemDto> apps)
    {
        foreach (var app in apps.Where(item => item.CanUpdate && !item.IsPaused))
        {
            var failed = app.ActionsOnly
                ? app.LastActionRun is { } run && FailedActionStatuses.Contains(run.Status)
                : app.LiveEnvironment?.Status is "Failed" or "RunnerOffline";
            if (!failed) continue;
            yield return new($"{HomeCardKeys.AppFailed}:{app.Id}", HomeCardKeys.AppFailed, "error", $"{app.Name} is failing",
                app.ActionsOnly ? "Its last Action run failed." : ShortReason(app.LiveEnvironment?.LastDeploymentError) ?? "It is not running.",
                "Open app", $"/apps/{app.Id}", false, app.Id);
        }
    }

    /// <summary>One card per connection between apps that waits for this person to choose the app or to decide.</summary>
    public static IEnumerable<HomeCard> ConnectionCards(IEnumerable<AppConnectionView> waiting) => waiting.Where(CanBeActedOn).Select(view =>
    {
        var key = $"{HomeCardKeys.AppConnection}:{view.App.Id}:{view.Name}";
        if (view.Provider is not { } provider)
            return new HomeCard(key, HomeCardKeys.AppConnection, "warn", $"{view.App.Name} needs another app",
                $"Choose the app it may ask to use. It looks for {view.WantedApp}.", "Choose app", ConnectionsPath(view.App.Id), false, view.App.Id);
        return view.Allowed.Count > 0
            ? new(key, HomeCardKeys.AppConnection, "warn", $"{view.App.Name} asks for more from {provider.Name}",
                "What was approved before goes on; the new part waits.", "Review", ConnectionsPath(provider.Id), false, provider.Id)
            : new(key, HomeCardKeys.AppConnection, "warn", $"{view.App.Name} asks to use {provider.Name}", view.Summary ?? view.Offer,
                "Review", ConnectionsPath(provider.Id), false, provider.Id);
    });

    internal static bool CanBeActedOn(AppConnectionView view) => view.Provider is not null || view.Choices.Count > 0;

    internal static string ConnectionsPath(Guid appId) => $"/apps/{appId}?view=connections";

    public static IEnumerable<HomeCard> NoticeCards(IEnumerable<Models.AppListItemDto> apps) => apps
        .Where(app => app is { CanUpdate: true, IsPaused: false, LiveEnvironment.RuntimeNotice: not null })
        .Select(app => new HomeCard($"{HomeCardKeys.AppNotice}:{app.Id}", HomeCardKeys.AppNotice, "warn", $"{app.Name} needs a look",
            ShortReason(app.LiveEnvironment!.RuntimeNotice)!, "Open app", $"/apps/{app.Id}", false, app.Id));

    /// <summary>One short line of a deployment error: its first line and, when it has more, the last (a traceback ends with the cause).</summary>
    internal static string? ShortReason(string? error)
    {
        var lines = (error ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;
        var text = lines.Length == 1 ? lines[0] : $"{lines[0].TrimEnd(':')}: {lines[^1]}";
        return text.Length <= 200 ? text : text[..199] + "…";
    }

    private static bool BackupRecent(InstallationBackupStatus backup)
        => backup.Available && backup.LastSuccessAt is { } at && DateTimeOffset.UtcNow - at <= InstallationBackups.StaleAfter;

    private async Task<HomeCard?> ServerUpdateAsync(CancellationToken token)
    {
        var latest = await releases.GetLatestVersionAsync(token);
        if (InstallationUpdate.Parse(configuration["Installation:Version"]) is not { } current
            || InstallationUpdate.Parse(latest) is not { } newest || newest <= current) return null;
        return new(HomeCardKeys.ServerUpdate, HomeCardKeys.ServerUpdate, "warn", "Update Automaton",
            $"{latest} is available. This server runs {configuration["Installation:Version"]}.", "Open server", "/server", false);
    }

    private async Task<List<HomeCard>> DiskCardsAsync(CancellationToken token)
    {
        var json = await db.Runners.AsNoTracking()
            .Where(runner => runner.DeletionRequestedAtUtc == null && runner.MachineHostHealthJson != null)
            .Select(runner => runner.MachineHostHealthJson).ToListAsync(token);
        return DiskCards(json.Select(HostHealthReportService.Parse));
    }

    internal const long UpdateNeedsFreeBytes = 10L * 1024 * 1024 * 1024;
    internal const int DiskWarningPercent = 80;

    /// <summary>One card per host disk that is 80% full (the main disk also when under 10 GiB free), naming the disk. A host that reports no disk list is judged by its single disk, as the Server page does.</summary>
    internal static List<HomeCard> DiskCards(IEnumerable<MachineHostHealth?> hosts)
    {
        var cards = new List<HomeCard>();
        foreach (var host in hosts.OfType<MachineHostHealth>())
        {
            var single = host.Disks is not { Count: > 0 };
            foreach (var disk in HostDisks(host))
                if (DiskCard(disk, single) is { } card && cards.All(other => other.Key != card.Key)) cards.Add(card);
        }
        return cards;
    }

    private static IReadOnlyList<HostDisk> HostDisks(MachineHostHealth host)
        => host.Disks is { Count: > 0 } list ? list
            : host.DiskTotalBytes is > 0 && host.DiskAvailableBytes is { } free ? [new HostDisk("/", host.DiskTotalBytes.Value, free)] : [];

    private static HomeCard? DiskCard(HostDisk disk, bool single)
    {
        if (disk.TotalBytes <= 0) return null;
        var main = disk.MountPoint == "/";
        var usedPercent = (disk.TotalBytes - disk.AvailableBytes) * 100.0 / disk.TotalBytes;
        if (usedPercent < DiskWarningPercent && !(main && disk.AvailableBytes < UpdateNeedsFreeBytes)) return null;
        var name = single ? "The disk" : main ? "The main disk (/)" : $"The Docker disk ({disk.MountPoint})";
        var detail = $"{name} is {usedPercent:0}% full, {disk.AvailableBytes / (1024.0 * 1024 * 1024):0.0} GiB free."
            + (main ? " A server update needs 10 GiB free." : "");
        return new($"{HomeCardKeys.DiskLowPrefix}{disk.MountPoint}", HomeCardKeys.DiskLow, "warn",
            single ? "The disk is low" : main ? "The main disk is low" : "The Docker disk is low", detail, "Open server", "/server", false);
    }

    private async Task<HomeCard?> GatewayCardAsync(CancellationToken token)
    {
        var runners = await db.Runners.AsNoTracking().Where(runner => runner.DeletionRequestedAtUtc == null)
            .Select(runner => new { runner.Id, runner.Name }).ToListAsync(token);
        return GatewayCard(runners.Select(runner => (runner.Id, runner.Name)), DateTimeOffset.UtcNow);
    }

    internal static HomeCard? GatewayCard(IEnumerable<(Guid Id, string Name)> runners, DateTimeOffset now)
    {
        foreach (var (id, name) in runners)
            if (RuntimeNotices.Get(id, now) is { } problem)
                return new(HomeCardKeys.GatewayUpdate, HomeCardKeys.GatewayUpdate, "warn", $"The app gateway of {name} was not updated", problem, "Open server", "/server", false);
        return null;
    }

    private async Task<HomeCard?> RunnerUpdatesAsync(CancellationToken token)
    {
        var image = runnerOptions.Value.DockerImage;
        var runners = await db.Runners.AsNoTracking()
            .Where(runner => runner.DeletionRequestedAtUtc == null && runner.InstallationId != null && runner.InstallationId != "")
            .Select(runner => runner.ImageDigest).ToListAsync(token);
        var outdated = runners.Count(digest => !RunnerUpgradeService.IsCurrent(digest, image));
        return outdated == 0 ? null : new(HomeCardKeys.RunnerUpdate, HomeCardKeys.RunnerUpdate, "warn",
            outdated == 1 ? "A Runner can be updated" : $"{outdated} Runners can be updated",
            "A newer Runner version is available.", "Open server", "/server", false);
    }
}
