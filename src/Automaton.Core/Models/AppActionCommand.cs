using System.Text.Json;

namespace Automaton.Core.Models;

/// <summary>App Action management payload fetched over authenticated HTTPS, never placed in RabbitMQ.</summary>
public sealed record AppActionCommand(string Kind, JsonElement Payload)
{
    public static AppActionCommand Create<T>(string kind, T payload)
        => new(kind, JsonSerializer.SerializeToElement(payload));
    public T Read<T>() => Payload.Deserialize<T>() ?? throw new InvalidDataException("App Action payload is required.");
}

/// <summary>Asks a Machine Management Runner to replace itself with the script the server prepared for it.</summary>
public sealed record UpgradeRunnerRequest(Guid RunnerId, string Script);

/// <summary>Whether the Runner's helper container has started an upgrade.</summary>
public sealed record UpgradeRunnerStarted(bool Started);

/// <summary>State of the helper container that upgrades a Runner: none, running, succeeded or failed.</summary>
public sealed record RunnerUpgradeHelperStatus(string State, string? Log);

/// <summary>Asks a Machine Management Runner to free host disk space: unused Docker images and build cache older than <paramref name="KeepDays"/> days, and archived journal files above <paramref name="JournalLimitMb"/> MB.</summary>
public sealed record HostCleanupRequest(int KeepDays, int JournalLimitMb);

/// <summary>What a host cleanup freed, in bytes, and a short plain-text summary of each step.</summary>
public sealed record HostCleanupResult(long BytesFreed, string Summary);

/// <summary>Asks a Machine Management Runner for the last <paramref name="Lines"/> lines of one app's container output.</summary>
public sealed record ReadAppLogsRequest(Guid AppId, Guid DeploymentTargetId, int Lines);

/// <summary>The recent output of one app's container; <paramref name="Running"/> is false when it has no container.</summary>
public sealed record ReadAppLogsResult(Guid AppId, Guid DeploymentTargetId, bool Running, string Text);

/// <summary>Docker's own disk figures on one machine: what images, containers, volumes and build cache use, in bytes.</summary>
public sealed record HostDiskReport(long ImagesBytes, long ContainersBytes, long VolumesBytes, long BuildCacheBytes, long ReclaimableBytes);

/// <summary>What installing the OS security updates on one machine did: whether it succeeded, a short tail of the installer's output and whether the machine now needs a restart.</summary>
public sealed record HostOsUpdateResult(bool Succeeded, string Summary, bool RestartRequired);

/// <summary>The Runner accepted a restart of the machine; it happens a minute later, so the answer can still be delivered.</summary>
public sealed record HostRebootResult(bool Scheduled);

/// <summary>One address for a fail2ban unban or allowlist; the Runner accepts only a single IPv4 or IPv6 address.</summary>
public sealed record Fail2BanAddressRequest(string Ip);

/// <summary>What the Runner did about an address; <c>Jails</c> are the jails it was changed in.</summary>
public sealed record Fail2BanActionResult(string Ip, IReadOnlyList<string> Jails);

/// <summary>A script for the Runner to run as root on its machine. The script is the one place app text reaches a shell; <paramref name="Stdin"/> carries secrets and is never put in arguments or the environment.</summary>
public sealed record HostExecRequest(string Script, string? Stdin, int TimeoutSeconds)
{
    public const int DefaultTimeoutSeconds = 30 * 60;
    public const int MaximumTimeoutSeconds = 2 * 60 * 60;
    public const int MaximumScriptLength = 100_000;
    public const int MaximumStdinLength = 64 * 1024;
}

/// <summary>What the script did: its exit code (-1 when it was stopped at the timeout) and its output with every input line that looks like a secret replaced by <c>***</c>.</summary>
public sealed record HostExecResult(int ExitCode, bool TimedOut, string Output, string Error, DateTime StartedUtc, DateTime EndedUtc);

/// <summary>Where a machine's backup goes. Sent with each backup job and never written to the Runner's disk.</summary>
public sealed record BackupStorageAccess(string Endpoint, string Bucket, string Region, string AccessKey, string SecretKey);

/// <summary>Asks a Machine Management Runner to back up its own apps to its restic repository (<paramref name="Storage"/> null means local only).</summary>
public sealed record HostBackupRequest(Guid RunnerId, string RepositoryPassword, BackupStorageAccess? Storage, int Keep);

/// <summary>What one machine's backup did: apps backed up, bytes added, seconds taken and per-app errors.</summary>
public sealed record HostBackupResult(int Apps, long BytesAdded, int Seconds, IReadOnlyList<string> Errors);

/// <summary>Asks a Machine Management Runner to restore one app's data from the newest snapshot of a restic repository: its own local one, or (when <paramref name="Storage"/> is set) the repository of <paramref name="SourceRunnerId"/> in the bucket, pulled into the local one first.</summary>
public sealed record HostRestoreRequest(Guid RunnerId, Guid AppId, string RepositoryPassword, BackupStorageAccess? Storage, Guid SourceRunnerId, string SourcePassword);

/// <summary>What one app restore did: the safety snapshot taken first, the snapshot restored and seconds taken.</summary>
public sealed record HostRestoreResult(string SafetySnapshot, string Restored, int Seconds);

/// <summary>Asks a Machine Management Runner to prove its backups restore: check its local repository, then restore one app's newest snapshot into a throwaway folder.</summary>
public sealed record HostDrillRequest(Guid RunnerId, string RepositoryPassword);

/// <summary>What one drill did: apps held in the repository, the app restored, files restored and seconds taken.</summary>
public sealed record HostDrillResult(int AppsInRepository, Guid? AppRestored, int FilesRestored, int Seconds);
