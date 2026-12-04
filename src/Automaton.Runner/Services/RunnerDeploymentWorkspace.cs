using System.IO.Compression;
using System.Text.Json;
using Automaton.Core.Models;
using Serilog;

namespace Automaton.Runner.Console.Services;

internal sealed class RunnerDeploymentWorkspace(RunnerWorkspaceService workspace)
{
    private readonly ILogger logger = Log.ForContext<RunnerDeploymentWorkspace>();
    private const long MaximumExtractedBytes = 250L * 1024 * 1024;
    private const int MaximumArchiveEntries = 20_000;

    public static AppDeploymentPackageManifest LoadManifest(string extractRoot, Guid requestAppId)
    {
        var manifestPath = Path.Combine(extractRoot, "manifest.json");
        if (!File.Exists(manifestPath))
            throw new InvalidOperationException("Deployment package is missing manifest.json.");
        var manifest = JsonSerializer.Deserialize<AppDeploymentPackageManifest>(File.ReadAllText(manifestPath));
        if (manifest is null || manifest.Version != 1 || string.IsNullOrWhiteSpace(manifest.AppId))
            throw new InvalidOperationException("Deployment package manifest is invalid.");
        if (!Guid.TryParse(manifest.AppId, out var manifestAppId) || manifestAppId != requestAppId)
            throw new InvalidOperationException("Deployment package manifest app ID does not match the deployment request.");
        ApplicationContractValidator.EnsureDeployable(manifest.Application);
        var packagedCompose = ApplicationComposeParser.LoadFromDirectory(Path.Combine(extractRoot, "source"));
        if (!ApplicationComposeParser.AreEquivalent(packagedCompose, manifest.Application.Compose))
            throw new InvalidOperationException("Deployment package Compose source does not match its normalized manifest.");
        return manifest;
    }

    public string? CreateSnapshotIfNeeded(Guid appId, Guid deploymentTargetId)
    {
        var targetRoot = workspace.GetDeploymentTargetRoot(appId, deploymentTargetId);
        if (!Directory.Exists(targetRoot)) return null;
        var roots = new[]
        {
            workspace.GetAppSourceRoot(appId, deploymentTargetId),
            workspace.GetAppArtifactsRoot(appId, deploymentTargetId)
        };
        if (!roots.Any(Directory.Exists)) return null;
        var snapshotRoot = Path.Combine(
            workspace.GetAppVersionsDirectory(appId, deploymentTargetId),
            DateTime.UtcNow.ToString("yyyyMMddHHmmss"));
        foreach (var root in roots.Where(Directory.Exists))
        {
            var name = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            CopyDirectory(root, Path.Combine(snapshotRoot, name), name == "artifacts" ? IsActionVersionsPath : null);
        }
        RecordActionVersions(appId, deploymentTargetId, snapshotRoot);
        return snapshotRoot;
    }

    private static string VersionListPath(string snapshotPath) => Path.Combine(snapshotPath, "action-versions.txt");

    // The saved builds an Action had when the snapshot was taken, so a rollback can undo every change to them.
    private void RecordActionVersions(Guid appId, Guid deploymentTargetId, string snapshotPath)
    {
        var actions = workspace.GetAppRuntimeActionsDirectory(appId, deploymentTargetId);
        var lines = new List<string>();
        if (Directory.Exists(actions))
            foreach (var action in Directory.GetDirectories(actions))
            {
                var versions = Path.Combine(action, "versions");
                if (!Directory.Exists(versions)) continue;
                lines.AddRange(Directory.GetDirectories(versions)
                    .Select(version => $"{Path.GetFileName(action)}/{Path.GetFileName(version)}"));
            }
        Directory.CreateDirectory(snapshotPath);
        File.WriteAllLines(VersionListPath(snapshotPath), lines);
    }

    private static void DropVersionsAddedSinceSnapshot(string versionsRoot, string actionKey, HashSet<string> recorded)
    {
        foreach (var version in Directory.GetDirectories(versionsRoot))
            if (!recorded.Contains($"{actionKey}/{Path.GetFileName(version)}"))
                Directory.Delete(version, recursive: true);
    }

    /// <summary>Removes snapshots left by earlier deploys.</summary>
    public void DeleteOldSnapshots(Guid appId, Guid deploymentTargetId)
    {
        var root = workspace.GetAppVersionsDirectory(appId, deploymentTargetId);
        if (!Directory.Exists(root)) return;
        foreach (var directory in Directory.GetDirectories(root))
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.Warning(exception, "Could not delete the old deployment snapshot {Snapshot}", directory);
            }
        }
    }

    // artifacts/current/actions/<key>/versions: earlier Action builds, kept in place, never copied.
    private static bool IsActionVersionsPath(string relativePath)
    {
        var parts = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Length >= 5 && parts[0] == "current" && parts[1] == "actions" && parts[3] == "versions";
    }

    private static string KeptVersionsRoot(string snapshotPath) => Path.Combine(snapshotPath, "kept-versions");

    private void KeepActionVersions(Guid appId, Guid deploymentTargetId, string snapshotPath)
    {
        var actions = workspace.GetAppRuntimeActionsDirectory(appId, deploymentTargetId);
        if (!Directory.Exists(actions)) return;
        foreach (var action in Directory.GetDirectories(actions))
        {
            var versions = Path.Combine(action, "versions");
            if (!Directory.Exists(versions)) continue;
            var target = Path.Combine(KeptVersionsRoot(snapshotPath), Path.GetFileName(action));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            DeleteDirectoryIfExists(target);
            Directory.Move(versions, target);
        }
    }

    private void ReturnActionVersions(Guid appId, Guid deploymentTargetId, string snapshotPath)
    {
        var kept = KeptVersionsRoot(snapshotPath);
        if (!Directory.Exists(kept)) return;
        var listPath = VersionListPath(snapshotPath);
        var recorded = File.Exists(listPath) ? File.ReadAllLines(listPath).ToHashSet(StringComparer.Ordinal) : null;
        foreach (var directory in Directory.GetDirectories(kept))
        {
            var action = workspace.GetAppActionRuntimeRoot(appId, deploymentTargetId, Path.GetFileName(directory));
            if (!Directory.Exists(action)) continue;
            var versions = Path.Combine(action, "versions");
            DeleteDirectoryIfExists(versions);
            Directory.Move(directory, versions);
            if (recorded is not null) DropVersionsAddedSinceSnapshot(versions, Path.GetFileName(directory), recorded);
        }
    }

    public void CleanDeploymentRoots(Guid appId, Guid deploymentTargetId, bool includeRuntime = true)
    {
        DeleteDirectoryIfExists(workspace.GetAppSourceRoot(appId, deploymentTargetId));
        if (includeRuntime) DeleteArtifactsKeepingActionVersions(appId, deploymentTargetId);
        DeleteDirectoryIfExists(workspace.GetAppCacheRoot(appId, deploymentTargetId));
    }

    // Earlier Action builds must survive a clean deploy that later fails, so they are set aside and put back.
    private void DeleteArtifactsKeepingActionVersions(Guid appId, Guid deploymentTargetId)
    {
        var artifacts = workspace.GetAppArtifactsRoot(appId, deploymentTargetId);
        // Outside snapshots/, so the next deploy's snapshot cleanup cannot delete it after a process death.
        var holding = Path.Combine(workspace.GetAppAutomationRoot(appId, deploymentTargetId), "clean-kept");
        ReturnActionVersionsCreating(appId, deploymentTargetId, holding); // builds left by a process that died mid-clean
        DeleteDirectoryIfExists(holding);
        KeepActionVersions(appId, deploymentTargetId, holding);
        DeleteDirectoryIfExists(artifacts);
        ReturnActionVersionsCreating(appId, deploymentTargetId, holding);
        DeleteDirectoryIfExists(holding);
    }

    private void ReturnActionVersionsCreating(Guid appId, Guid deploymentTargetId, string holding)
    {
        var kept = KeptVersionsRoot(holding);
        if (!Directory.Exists(kept)) return;
        foreach (var directory in Directory.GetDirectories(kept))
        {
            var versions = Path.Combine(
                workspace.GetAppActionRuntimeRoot(appId, deploymentTargetId, Path.GetFileName(directory)), "versions");
            if (Directory.Exists(versions)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(versions)!);
            Directory.Move(directory, versions);
        }
    }

    public void RestoreSnapshot(Guid appId, Guid deploymentTargetId, string snapshotPath, bool restoreRuntime = true)
    {
        if (!Directory.Exists(snapshotPath))
            throw new DirectoryNotFoundException("The previous App snapshot is unavailable.");
        DeleteDirectoryIfExists(workspace.GetAppSourceRoot(appId, deploymentTargetId));
        if (restoreRuntime) KeepActionVersions(appId, deploymentTargetId, snapshotPath);
        if (restoreRuntime) DeleteDirectoryIfExists(workspace.GetAppArtifactsRoot(appId, deploymentTargetId));
        var source = Path.Combine(snapshotPath, "source");
        var runtime = Path.Combine(snapshotPath, "artifacts");
        if (Directory.Exists(source)) CopyDirectory(source, workspace.GetAppSourceRoot(appId, deploymentTargetId));
        if (restoreRuntime && Directory.Exists(runtime))
            CopyDirectory(runtime, workspace.GetAppArtifactsRoot(appId, deploymentTargetId));
        if (restoreRuntime) ReturnActionVersions(appId, deploymentTargetId, snapshotPath);
    }

    public void RestoreActionRoots(Guid appId, Guid deploymentTargetId, string? snapshotPath)
    {
        var sourceActions = workspace.GetAppSourceActionsDirectory(appId, deploymentTargetId);
        var runtimeActions = workspace.GetAppRuntimeActionsDirectory(appId, deploymentTargetId);
        if (snapshotPath is not null) KeepActionVersions(appId, deploymentTargetId, snapshotPath);
        DeleteDirectoryIfExists(sourceActions);
        DeleteDirectoryIfExists(runtimeActions);
        if (snapshotPath is null) return;

        CopySnapshotDirectory(Path.Combine(snapshotPath, "source", "actions"), sourceActions);
        CopySnapshotDirectory(Path.Combine(snapshotPath, "artifacts", "current", "actions"), runtimeActions);
        ReturnActionVersions(appId, deploymentTargetId, snapshotPath);
    }

    private static void CopySnapshotDirectory(string source, string destination)
    {
        if (Directory.Exists(source)) CopyDirectory(source, destination);
    }

    public static void ValidateIncomingActions(string extractRoot)
    {
        var sourceRoot = Path.Combine(extractRoot, "source");
        foreach (var action in AppActionManifestParser.Discover(sourceRoot))
        {
            var entrypoint = Path.GetFullPath(Path.Combine(action.DirectoryPath, action.Manifest.Spec.Entrypoint));
            var actionRoot = Path.GetFullPath(action.DirectoryPath);
            if (!entrypoint.StartsWith(actionRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(entrypoint))
                throw new InvalidOperationException($"Action '{action.Key}' entrypoint does not exist inside its Action folder.");
        }
    }

    public void SynchronizeActionRoots(Guid appId, Guid deploymentTargetId, string extractRoot)
    {
        var incomingRoot = Path.Combine(extractRoot, "source", "actions");
        // Deployment packages are complete source snapshots. A missing actions/
        // directory therefore means that the App now has zero Actions (ZIP files
        // cannot reliably represent empty directories).
        var incomingKeys = Directory.Exists(incomingRoot)
            ? Directory.GetDirectories(incomingRoot).Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string?>(StringComparer.Ordinal);
        DeleteDirectoryIfExists(workspace.GetAppSourceActionsDirectory(appId, deploymentTargetId));
        var runtimeRoot = workspace.GetAppRuntimeActionsDirectory(appId, deploymentTargetId);
        if (!Directory.Exists(runtimeRoot)) return;
        foreach (var directory in Directory.GetDirectories(runtimeRoot)
            .Where(directory => !incomingKeys.Contains(Path.GetFileName(directory))))
            Directory.Delete(directory, recursive: true);
    }

    public static int CopyTreeIfExists(string sourceRoot, string destinationRoot)
        => Directory.Exists(sourceRoot) ? CopyDirectory(sourceRoot, destinationRoot) : 0;

    public static int CopyDirectory(string sourceRoot, string destinationRoot, Func<string, bool>? skip = null)
    {
        Directory.CreateDirectory(destinationRoot);
        var files = Directory.GetFiles(sourceRoot, "*", SearchOption.AllDirectories);
        var copied = 0;
        foreach (var sourceFile in files)
        {
            var relativePath = Path.GetRelativePath(sourceRoot, sourceFile);
            if (skip is not null && skip(relativePath)) continue;
            copied++;
            var destinationFile = Path.Combine(destinationRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationFile)!);
            File.Copy(sourceFile, destinationFile, overwrite: true);
        }
        return copied;
    }

    public static int CopyDirectoryPreservingInternalLinks(
        string sourceRoot,
        string destinationRoot,
        string containmentRoot)
    {
        var fullRoot = Path.GetFullPath(containmentRoot);
        var fullSource = Path.GetFullPath(sourceRoot);
        var relativeSource = Path.GetRelativePath(fullRoot, fullSource);
        if (Path.IsPathRooted(relativeSource) || relativeSource == ".."
            || relativeSource.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Build output is outside the build workspace.");

        RejectLink(fullRoot);
        var current = fullRoot;
        foreach (var segment in relativeSource.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            RejectLink(current);
        }

        ValidateContainedTree(fullSource);
        Directory.CreateDirectory(destinationRoot);
        return CopyContainedTree(
            fullSource,
            Path.GetFullPath(destinationRoot),
            fullSource,
            Path.GetFullPath(destinationRoot));
    }

    public static int CopyRuntimeTreeIfExists(string sourceRoot, string destinationRoot)
        => Directory.Exists(sourceRoot)
            ? CopyDirectoryPreservingInternalLinks(sourceRoot, destinationRoot, sourceRoot)
            : 0;

    private static void ValidateContainedTree(string sourceRoot)
    {
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        ValidateContainedDirectory(
            sourceRoot,
            sourceRoot,
            new HashSet<string>(pathComparer),
            new HashSet<string>(pathComparer));
    }

    private static void ValidateContainedDirectory(
        string directory,
        string allowedRoot,
        HashSet<string> activeDirectories,
        HashSet<string> validatedDirectories)
    {
        var resolvedDirectory = Path.GetFullPath(directory);
        if (activeDirectories.Contains(resolvedDirectory))
            throw new InvalidOperationException("Deployment artifact contains a cyclic directory link.");
        if (validatedDirectories.Contains(resolvedDirectory)) return;

        activeDirectories.Add(resolvedDirectory);
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(resolvedDirectory))
            {
                var resolvedEntry = ResolveContainedTreeEntry(entry, allowedRoot);
                if (resolvedEntry.IsDirectory)
                    ValidateContainedDirectory(
                        resolvedEntry.TargetPath,
                        allowedRoot,
                        activeDirectories,
                        validatedDirectories);
            }
        }
        finally
        {
            activeDirectories.Remove(resolvedDirectory);
        }

        validatedDirectories.Add(resolvedDirectory);
    }

    private static int CopyContainedTree(
        string sourceRoot,
        string destinationRoot,
        string allowedRoot,
        string destinationTreeRoot)
    {
        var copiedFiles = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(sourceRoot))
        {
            var resolvedEntry = ResolveContainedTreeEntry(entry, allowedRoot);
            var destination = Path.Combine(destinationRoot, Path.GetFileName(entry));
            if (resolvedEntry.IsLink)
            {
                var targetDestination = Path.GetFullPath(Path.Combine(destinationTreeRoot, resolvedEntry.RelativeTargetPath!));
                var linkTarget = Path.GetRelativePath(Path.GetDirectoryName(destination)!, targetDestination);
                if (resolvedEntry.IsDirectory)
                    Directory.CreateSymbolicLink(destination, linkTarget);
                else
                    File.CreateSymbolicLink(destination, linkTarget);
                copiedFiles++;
            }
            else if (resolvedEntry.IsDirectory)
            {
                Directory.CreateDirectory(destination);
                copiedFiles += CopyContainedTree(resolvedEntry.TargetPath, destination, allowedRoot, destinationTreeRoot);
            }
            else
            {
                File.Copy(resolvedEntry.TargetPath, destination, overwrite: true);
                copiedFiles++;
            }
        }

        return copiedFiles;
    }

    private static ContainedTreeEntry ResolveContainedTreeEntry(string entry, string allowedRoot)
    {
        var attributes = File.GetAttributes(entry);
        if ((attributes & FileAttributes.ReparsePoint) == 0)
            return new ContainedTreeEntry(entry, null, (attributes & FileAttributes.Directory) != 0);

        FileSystemInfo fileSystemEntry = (attributes & FileAttributes.Directory) != 0
            ? new DirectoryInfo(entry)
            : new FileInfo(entry);
        var target = fileSystemEntry.ResolveLinkTarget(returnFinalTarget: true)
            ?? throw new InvalidOperationException($"Deployment artifact contains a broken link at '{entry}'.");
        var targetPath = Path.GetFullPath(target.FullName);
        var relativeTargetPath = Path.GetRelativePath(allowedRoot, targetPath);
        if (Path.IsPathRooted(relativeTargetPath)
            || relativeTargetPath == ".."
            || relativeTargetPath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException($"Deployment artifact link escapes its declared output directory at '{entry}'.");

        return new ContainedTreeEntry(targetPath, relativeTargetPath,
            (File.GetAttributes(targetPath) & FileAttributes.Directory) != 0);
    }

    private sealed record ContainedTreeEntry(string TargetPath, string? RelativeTargetPath, bool IsDirectory)
    {
        public bool IsLink => RelativeTargetPath is not null;
    }

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Build output may not contain symbolic links or reparse points.");
    }

    public static void DeleteDirectoryIfExists(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    public static void ExtractPackageSafely(string packagePath, string destinationRoot)
    {
        using var archive = ZipFile.OpenRead(packagePath);
        if (archive.Entries.Count > MaximumArchiveEntries)
            throw new InvalidOperationException($"Deployment package exceeds the {MaximumArchiveEntries} entry limit.");
        long totalBytes = 0;
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var unixFileType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixFileType is 0xA000 or 0x6000 or 0x2000)
                throw new InvalidOperationException($"Deployment package contains an unsupported link or device entry: {entry.FullName}");
            AppActionManifestParser.ValidateRelativePath(entry.FullName, "package entry");
            totalBytes = checked(totalBytes + entry.Length);
            if (totalBytes > MaximumExtractedBytes)
                throw new InvalidOperationException("Deployment package exceeds the 250 MB extracted-size limit.");
            var target = Path.GetFullPath(Path.Combine(destinationRoot, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
            var fullRoot = Path.GetFullPath(destinationRoot);
            if (!target.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("Deployment package entry escapes the staging directory.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
    }
}
