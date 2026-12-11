using Automaton.Api.Data;
using Automaton.Api.Entities;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services;

public sealed record BackupAlertObservation(string Event, string Subject, bool? Failed, string? Reason, string? RecoveredText = null);

/// <summary>Emails the system administrators once on a backup or restore-check failure and once on recovery; last state is kept in settings.</summary>
public sealed class BackupAlertService(ApplicationDbContext db, SmtpSettingsService smtp, IConfiguration configuration, ConfigurationService server,
    BackupWebhookService webhook, BackupOffsiteWatch offsite, ILogger<BackupAlertService> logger)
{
    public const string EnabledKey = "BackupAlerts.Enabled";
    public const string BackupEvent = "backup", RestoreCheckEvent = "restore-check";
    private const string CheckInKey = "BackupAlerts.CheckedIn";
    private const string StatePrefix = "BackupAlerts.State.";
    private const int MaxReasonLength = 200;

    public async Task<bool> IsEnabledAsync(CancellationToken token)
        => (await db.Settings.AsNoTracking().SingleOrDefaultAsync(item => item.Key == EnabledKey, token))?.Value != "false";

    public async Task SetEnabledAsync(bool enabled, CancellationToken token)
    {
        await SaveAsync(EnabledKey, enabled ? "true" : "false", "Email administrators when a backup or restore check fails.", token);
        await db.SaveChangesAsync(token);
    }

    public async Task CheckAsync(CancellationToken token)
    {
        var backup = await InstallationBackups.ReadAsync(configuration, token);
        var restore = await RestoreCheck.ReadAsync(configuration, token);
        var failed = backup.Available ? !string.IsNullOrWhiteSpace(backup.LastError) : (bool?)null;
        List<BackupAlertObservation> observations = [
            new(BackupEvent, "Backup", failed, backup.LastError),
            new(RestoreCheckEvent, "Restore check", restore.Enabled ? restore.Failed : null, restore.Latest?.Message),
            .. await offsite.ObserveAsync(token)];
        await ApplyAsync(observations, token);
        if (failed == false) await CheckInAsync(backup.LastSuccessAt, token);
    }

    public async Task<bool> SendTestAsync(CancellationToken token)
    {
        var sent = await webhook.PostAsync("test", $"Test alert from {NotifyEmailService.ServerHost(server.WebsiteUrl)}: backup alerts reach this address.", token) ?? false;
        var recipients = await RecipientsAsync(token);
        if (!await IsEnabledAsync(token) || recipients.Count == 0 || !SmtpSettingsService.IsConfigured((await smtp.GetEffectiveAsync(token)).Config)) return sent;
        try
        {
            await smtp.SendPlainAsync(recipients, "Test alert: backup alerts reach you", $"Backup alerts from {NotifyEmailService.ServerHost(server.WebsiteUrl)} reach this address.\n", token);
            return true;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning(error, "The test alert email was not sent");
            return sent;
        }
    }

    private async Task CheckInAsync(DateTimeOffset? lastSuccess, CancellationToken token)
    {
        if (lastSuccess is null) return;
        var stamp = lastSuccess.Value.ToUniversalTime().ToString("O");
        var last = (await db.Settings.AsNoTracking().SingleOrDefaultAsync(item => item.Key == CheckInKey, token))?.Value;
        if (last == stamp || await webhook.CheckInAsync(token) is not true) return;
        await SaveAsync(CheckInKey, stamp, "Last good backup reported to the check-in address.", token);
        await db.SaveChangesAsync(token);
    }

    internal async Task ApplyAsync(IReadOnlyList<BackupAlertObservation> observations, CancellationToken token)
    {
        var enabled = await IsEnabledAsync(token);
        foreach (var observation in observations.Where(item => item.Failed is not null))
        {
            var failed = observation.Failed!.Value;
            var key = StatePrefix + observation.Event;
            var last = (await db.Settings.AsNoTracking().SingleOrDefaultAsync(item => item.Key == key, token))?.Value;
            var recovered = !failed && last == "failed";
            if (failed == (last == "failed") && last is not null) continue;
            if ((failed || recovered) && !await DeliverAsync(observation, failed, enabled, token)) continue;
            await SaveAsync(key, failed ? "failed" : "ok", "Last backup alert state.", token);
            await db.SaveChangesAsync(token);
        }
    }

    private async Task<bool> DeliverAsync(BackupAlertObservation observation, bool failed, bool emailEnabled, CancellationToken token)
    {
        var emailed = emailEnabled ? await TrySendAsync(observation, failed, token) : (bool?)null;
        var host = NotifyEmailService.ServerHost(server.WebsiteUrl);
        var posted = await webhook.PostAsync(observation.Event, Compose(observation, failed, host, $"{server.WebsiteUrl?.TrimEnd('/')}/admin/backups").Subject, token);
        return (emailed, posted) is (null, null) || emailed == true || posted == true;
    }

    private async Task<bool> TrySendAsync(BackupAlertObservation observation, bool failed, CancellationToken token)
    {
        try
        {
            if (!SmtpSettingsService.IsConfigured((await smtp.GetEffectiveAsync(token)).Config)) return false;
            var recipients = await RecipientsAsync(token);
            if (recipients.Count == 0) return false;
            var host = NotifyEmailService.ServerHost(server.WebsiteUrl);
            var link = $"{server.WebsiteUrl?.TrimEnd('/')}/admin/backups";
            var (subject, text) = Compose(observation, failed, host, link);
            await smtp.SendPlainAsync(recipients, subject, text, token);
            return true;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning(error, "The {Event} alert email was not sent", observation.Event);
            return false;
        }
    }

    internal static (string Subject, string Text) Compose(BackupAlertObservation observation, bool failed, string host, string link)
    {
        if (!failed && observation.RecoveredText is { } recoveredText)
            return ($"{recoveredText} on {host}", $"{recoveredText} on {host}.\n\nBackups: {link}\n");
        if (!failed)
            return ($"{observation.Subject}s work again on {host}", $"{observation.Subject} works again on {host}.\n\nBackups: {link}\n");
        var reason = Reason(observation.Reason);
        return ($"{observation.Subject} failed on {host}: {reason}", $"{observation.Subject} failed on {host}.\n\nReason: {reason}\n\nBackups: {link}\n");
    }

    private static string Reason(string? reason)
    {
        var line = (reason ?? "").ReplaceLineEndings(" ").Trim();
        if (line.Length == 0) return "no reason was recorded";
        return line.Length > MaxReasonLength ? line[..MaxReasonLength] + "…" : line;
    }

    private Task<List<string>> RecipientsAsync(CancellationToken token)
    {
        var admins = db.UserRoles.Where(item => db.Roles.Any(role => role.Id == item.RoleId && role.Name == Enums.UserRole.SystemAdministrator)).Select(item => item.UserId);
        return db.Users.AsNoTracking().Where(user => !user.IsDeleted && user.Email != null && user.Email != "" && admins.Contains(user.Id))
            .Select(user => user.Email!).Distinct().ToListAsync(token);
    }

    private async Task SaveAsync(string key, string value, string description, CancellationToken token)
    {
        var row = await db.Settings.SingleOrDefaultAsync(item => item.Key == key, token);
        if (row is null) db.Settings.Add(new Setting { Key = key, Value = value, Description = description });
        else { row.Value = value; row.UpdatedAt = DateTime.UtcNow; }
    }
}

public sealed class BackupAlertMonitor(IServiceScopeFactory scopeFactory, ILogger<BackupAlertMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<BackupAlertService>().CheckAsync(stoppingToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning(error, "The backup alert check failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
