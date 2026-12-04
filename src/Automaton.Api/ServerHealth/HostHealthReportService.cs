using System.Text.Json;
using Automaton.Api.Data;
using Automaton.Api.Enums;
using Automaton.Core.Enums;
using Automaton.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.ServerHealth;

/// <summary>Stores and reads the host figures a Machine Management Runner reports.</summary>
public sealed class HostHealthReportService(ApplicationDbContext db)
{
    private static readonly TimeSpan MaximumClockSkew = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task ReportAsync(Guid apiKeyId, MachineHostHealth report, CancellationToken token)
    {
        var runner = await db.Runners.SingleOrDefaultAsync(item => item.ApiKeyId == apiKeyId, token);
        if (runner is null || runner.Purpose != RunnerPurposes.Managed
            || runner.ApplicationProfile != RunnerApplicationProfiles.MachineManagement
            || string.IsNullOrWhiteSpace(runner.InstallationId))
            throw new UnauthorizedAccessException("The API key is not assigned to a Machine Management Runner.");
        Validate(report);
        if (runner.MachineHostHealthMeasuredAtUtc >= report.MeasuredAtUtc) return;

        var previous = Parse(runner.MachineHostHealthJson)?.CrashLooping;
        runner.MachineHostHealthJson = JsonSerializer.Serialize(report, Json);
        runner.MachineHostHealthMeasuredAtUtc = report.MeasuredAtUtc;
        if (report.CrashLooping is not null) await ApplyCrashLoopsAsync(previous, report.CrashLooping, token);
        await db.SaveChangesAsync(token);
    }

    /// <summary>
    /// An app the report lists shows as failing (a running target becomes Failed); one the previous report listed and this
    /// one does not is healthy again. Targets failed for other reasons are not touched.
    /// </summary>
    private async Task ApplyCrashLoopsAsync(IReadOnlyList<CrashLoopingApp>? previous, IReadOnlyList<CrashLoopingApp> current, CancellationToken token)
    {
        var listed = current.Select(item => item.DeploymentTargetId).ToHashSet();
        var recovered = (previous ?? []).Select(item => item.DeploymentTargetId).Where(id => !listed.Contains(id)).ToHashSet();
        var ids = listed.Concat(recovered).Take(400).ToList();
        if (ids.Count == 0) return;
        var targets = await db.AppDeploymentTargets.Where(target => ids.Contains(target.Id)).ToListAsync(token);
        foreach (var target in targets)
        {
            var app = current.FirstOrDefault(item => item.DeploymentTargetId == target.Id)?.AppId
                ?? previous!.First(item => item.DeploymentTargetId == target.Id).AppId;
            if (app != target.WebAppId) continue;
            if (listed.Contains(target.Id) && target.Status == DeploymentTargetStatus.Running)
                (target.Status, target.UpdatedAt) = (DeploymentTargetStatus.Failed, DateTimeOffset.UtcNow);
            else if (recovered.Contains(target.Id) && target.Status == DeploymentTargetStatus.Failed && target.ActiveDeploymentOperationId is null)
                (target.Status, target.UpdatedAt) = (DeploymentTargetStatus.Running, DateTimeOffset.UtcNow);
        }
    }

    /// <summary>Targets the newest report of a Machine Management Runner lists as crash-looping.</summary>
    public static async Task<HashSet<Guid>> CrashLoopingTargetsAsync(ApplicationDbContext db, CancellationToken token)
    {
        var json = await db.Runners.AsNoTracking()
            .Where(item => item.ApplicationProfile == RunnerApplicationProfiles.MachineManagement && item.MachineHostHealthJson != null && item.DeletionRequestedAtUtc == null)
            .OrderByDescending(item => item.MachineHostHealthMeasuredAtUtc)
            .Select(item => item.MachineHostHealthJson).FirstOrDefaultAsync(token);
        return (Parse(json)?.CrashLooping ?? []).Select(item => item.DeploymentTargetId).ToHashSet();
    }

    /// <summary>The newest report of any Machine Management Runner, or null when none has reported.</summary>
    public async Task<MachineHostHealth?> LatestAsync(CancellationToken token)
    {
        var json = await db.Runners.AsNoTracking()
            .Where(item => item.ApplicationProfile == RunnerApplicationProfiles.MachineManagement && item.MachineHostHealthJson != null && item.DeletionRequestedAtUtc == null)
            .OrderByDescending(item => item.MachineHostHealthMeasuredAtUtc)
            .Select(item => item.MachineHostHealthJson).FirstOrDefaultAsync(token);
        return Parse(json);
    }

    /// <summary>The Machine Management Runner whose fail2ban report is the newest and shows fail2ban running, or null.</summary>
    public async Task<Guid?> LatestFail2BanRunnerAsync(CancellationToken token)
    {
        var rows = await db.Runners.AsNoTracking()
            .Where(item => item.ApplicationProfile == RunnerApplicationProfiles.MachineManagement && item.MachineHostHealthJson != null && item.DeletionRequestedAtUtc == null)
            .OrderByDescending(item => item.MachineHostHealthMeasuredAtUtc)
            .Select(item => new { item.Id, item.MachineHostHealthJson }).Take(20).ToListAsync(token);
        return rows.FirstOrDefault(row => Parse(row.MachineHostHealthJson)?.Fail2Ban is { Running: true })?.Id;
    }

    public static MachineHostHealth? Parse(string? json)
    {
        if (json is null) return null;
        try { return JsonSerializer.Deserialize<MachineHostHealth>(json, Json); }
        catch (JsonException) { return null; }
    }

    private static void Validate(MachineHostHealth report)
    {
        var measured = report.MeasuredAtUtc.Kind == DateTimeKind.Utc ? report.MeasuredAtUtc : report.MeasuredAtUtc.ToUniversalTime();
        if ((DateTime.UtcNow - measured).Duration() > MaximumClockSkew)
            throw new ArgumentException("The host health timestamp is outside the accepted clock-skew window.");
        long?[] sizes = [report.MemoryTotalBytes, report.MemoryAvailableBytes, report.DiskTotalBytes, report.DiskAvailableBytes,
            report.DockerImagesBytes, report.DockerContainersBytes, report.DockerVolumesBytes, report.DockerBuildCacheBytes, report.DockerUnusedImagesBytes, report.UptimeSeconds];
        if (sizes.Any(value => value < 0) || report.UpdatesPending < 0 || report.SecurityUpdates < 0)
            throw new ArgumentException("Host health values must not be negative.");
        ValidateDisks(report.Disks);
        ValidateApps(report.AppDisk);
        ValidateFail2Ban(report.Fail2Ban);
        ValidateHostSecurity(report.HostSecurity);
        if (report.CrashLooping is { Count: > 400 } || report.CrashLooping?.Any(item => item is null) == true)
            throw new ArgumentException("The crash-looping app list is too large.");
        if (report.MemoryAvailableBytes > report.MemoryTotalBytes || report.DiskAvailableBytes > report.DiskTotalBytes)
            throw new ArgumentException("Available space cannot exceed the total.");
        if (Length(report.OsName) > 200 || Length(report.OsVersion) > 100 || Length(report.RunnerVersion) > 80)
            throw new ArgumentException("A host health text value is too long.");
    }

    private static void ValidateDisks(IReadOnlyList<HostDisk>? disks)
    {
        if (disks is null) return;
        if (disks.Count > 8 || disks.Any(disk => disk is null || disk.MountPoint is null || disk.MountPoint.Length is 0 or > 200
                || disk.TotalBytes < 0 || disk.AvailableBytes < 0 || disk.AvailableBytes > disk.TotalBytes))
            throw new ArgumentException("Host disk values must not be negative or exceed the total, and at most 8 disks are accepted.");
    }

    private static void ValidateApps(IReadOnlyList<AppDiskUsage>? apps)
    {
        if (apps is null) return;
        if (apps.Count > 2000 || apps.Any(app => app.AppId == Guid.Empty
            || new[] { app.FilesBytes, app.DataBytes, app.LogsBytes, app.ContainerBytes, app.ImageBytes }.Any(value => value < 0)
            || app.MemoryBytes < 0 || app.CpuPercent is < 0 or > 1_000_000))
            throw new ArgumentException("App disk, CPU and memory values must not be negative, and at most 2000 apps are accepted.");
    }

    private static void ValidateFail2Ban(Fail2BanStatus? status)
    {
        if (status is null) return;
        if (status.Jails.Count > 100 || status.Jails.Any(jail => jail.Name.Length is 0 or > 100 || jail.CurrentBans.Count > 1000
                || jail.BannedLastHour < 0 || jail.BannedLast24Hours < 0
                || jail.CurrentBans.Any(ban => !System.Net.IPAddress.TryParse(ban.Ip, out _))))
            throw new ArgumentException("The fail2ban report is too large or has an invalid address.");
    }

    private static void ValidateHostSecurity(HostSecurityStatus? status)
    {
        if (status is null) return;
        if (Length(status.Firewall) > 40 || status.Findings.Count > 60 || status.Findings.Any(finding => finding is null
                || Length(finding.Id) is 0 or > 60 || Length(finding.Title) is 0 or > 200 || Length(finding.Detail) > 500))
            throw new ArgumentException("The host security report is too large.");
    }

    private static int Length(string? value) => value?.Length ?? 0;
}
