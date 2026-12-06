namespace Automaton.Api.Services;

public enum BackupKeyConfirmation { NoKey, Rejected, Confirmed }

public static class BackupKeyHandover
{
    public const string DefaultDirectory = "/app/backup-key-handover";
    private const string KeyFile = "backup-key";
    private const string ConfirmedFile = "confirmed";

    public static async Task<string?> ReadAsync(IConfiguration configuration, CancellationToken token)
    {
        var path = Path.Combine(Directory(configuration), KeyFile);
        var file = new FileInfo(path);
        if (!file.Exists || file.LinkTarget is not null || file.Length > 4096) return null;
        try { return (await File.ReadAllTextAsync(path, token)).Trim(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Only a pasted key that matches the recipient deletes the copy and leaves the marker the host's backup.sh turns into removing the original key.</summary>
    public static BackupKeyConfirmation Confirm(IConfiguration configuration, string? pastedKey, string? recipient)
    {
        var directory = Directory(configuration);
        var path = Path.Combine(directory, KeyFile);
        if (!File.Exists(path)) return BackupKeyConfirmation.NoKey;
        if (!BackupKeyProof.Matches(pastedKey, recipient)) return BackupKeyConfirmation.Rejected;
        try
        {
            File.WriteAllText(Path.Combine(directory, ConfirmedFile), string.Empty);
            File.Delete(path);
            return BackupKeyConfirmation.Confirmed;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return BackupKeyConfirmation.NoKey; }
    }

    private static string Directory(IConfiguration configuration)
        => configuration["Installation:BackupKeyHandoverDirectory"] ?? DefaultDirectory;
}
