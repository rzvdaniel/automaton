using System.Collections.Concurrent;
using Automaton.Core.Models;

namespace Automaton.Runner.Console.Services;

public class RunnerDeploymentService
{
    private readonly RunnerWorkspaceService runnerWorkspaceService;
    private readonly RunnerDeploymentResultJournal resultJournal;
    private readonly IAppRuntimeProcessManager runtimeProcessManager;
    private readonly RunnerApplicationDeploymentExecutor deploymentExecutor;
    private readonly ConcurrentDictionary<(Guid AppId, Guid TargetId), Guid> activeExecutionAttempts = new();
    private readonly ConcurrentDictionary<(Guid AppId, Guid TargetId), CancellationTokenSource> executionCancellations = new();
    private readonly AppTurns turns = new(() => { });

    public RunnerDeploymentService(
        RunnerWorkspaceService runnerWorkspaceService,
        IAppRuntimeProcessManager runtimeProcessManager,
        AppActionDeploymentService actionDeploymentService,
        IRunnerApplicationBuildExecutor? buildExecutor = null)
        : this(runnerWorkspaceService, runtimeProcessManager, actionDeploymentService, buildExecutor,
            new MachineWorkloadDiskAdmission())
    {
    }

    internal RunnerDeploymentService(
        RunnerWorkspaceService runnerWorkspaceService,
        IAppRuntimeProcessManager runtimeProcessManager,
        AppActionDeploymentService actionDeploymentService,
        IRunnerApplicationBuildExecutor? buildExecutor,
        MachineWorkloadDiskAdmission diskAdmission)
    {
        this.runnerWorkspaceService = runnerWorkspaceService;
        resultJournal = new RunnerDeploymentResultJournal(runnerWorkspaceService);
        this.runtimeProcessManager = runtimeProcessManager;
        var resolvedBuildExecutor = buildExecutor ?? new RunnerApplicationBuildExecutor(new DockerContainerRuntime());
        deploymentExecutor = new RunnerApplicationDeploymentExecutor(
            runnerWorkspaceService, runtimeProcessManager, actionDeploymentService, resolvedBuildExecutor, resultJournal,
            diskAdmission);
    }

    public async Task<DeployAppPackageResult> DeployPackage(DeployAppPackageRequest request)
    {
        var completedResult = await resultJournal.TryReadAsync(request);
        if (completedResult is not null)
            return completedResult;

        if (request.ExecutionAttemptId is not Guid executionAttemptId)
            return await DeployInTurnAsync(request, CancellationToken.None);

        var key = (request.AppId, request.DeploymentTargetId);
        activeExecutionAttempts[key] = executionAttemptId;
        var executionCancellation = new CancellationTokenSource();
        if (executionCancellations.TryGetValue(key, out var previousCancellation))
            previousCancellation.Cancel();
        executionCancellations[key] = executionCancellation;
        try
        {
            return await DeployInTurnAsync(request, executionCancellation.Token);
        }
        finally
        {
            executionCancellation.Cancel();
            executionCancellation.Dispose();
            if (activeExecutionAttempts.TryGetValue(key, out var activeAttempt)
                && activeAttempt == executionAttemptId)
            {
                ((ICollection<KeyValuePair<(Guid AppId, Guid TargetId), Guid>>)activeExecutionAttempts)
                    .Remove(new KeyValuePair<(Guid AppId, Guid TargetId), Guid>(key, executionAttemptId));
            }
            if (executionCancellations.TryGetValue(key, out var activeCancellation)
                && ReferenceEquals(activeCancellation, executionCancellation))
            {
                ((ICollection<KeyValuePair<(Guid AppId, Guid TargetId), CancellationTokenSource>>)executionCancellations)
                    .Remove(new KeyValuePair<(Guid AppId, Guid TargetId), CancellationTokenSource>(key, executionCancellation));
            }
        }
    }

    private async Task<DeployAppPackageResult> DeployInTurnAsync(DeployAppPackageRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await turns.RunAsync(request.AppId, request.DeploymentTargetId, token => DeployPackageCore(request, token), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            var result = new DeployAppPackageResult
            {
                DeploymentTargetId = request.DeploymentTargetId,
                Success = false,
                Message = "This deployment was canceled before it began, because the app was deleted or deployed again."
            };
            await deploymentExecutor.SaveResultWithoutChangingDeploymentOutcomeAsync(request, result);
            return result;
        }
    }

    private async Task<DeployAppPackageResult> DeployPackageCore(
        DeployAppPackageRequest request,
        CancellationToken executionCancellationToken)
        => await deploymentExecutor.DeployAsync(
            request,
            executionCancellationToken,
            () => EnsureExecutionAttemptIsCurrent(request, executionCancellationToken));

    private void EnsureExecutionAttemptIsCurrent(
        DeployAppPackageRequest request,
        CancellationToken executionCancellationToken)
    {
        executionCancellationToken.ThrowIfCancellationRequested();
        if (request.ExecutionAttemptId is Guid attemptId
            && (!activeExecutionAttempts.TryGetValue(
                    (request.AppId, request.DeploymentTargetId),
                    out var activeAttempt)
                || activeAttempt != attemptId))
        {
            throw new InvalidOperationException(
                "This deployment execution attempt was superseded before runtime promotion.");
        }
    }

    /// <summary>Runs a move under the deployment gate; false when the app is busy or another operation cancelled the move and went first.</summary>
    internal async Task<bool> TryMoveAsync(Guid appId, Guid deploymentTargetId, Func<CancellationToken, Task> move, CancellationToken cancellationToken)
    {
        try { return await turns.TryRetryAsync(appId, deploymentTargetId, move, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return false; }
    }

    /// <summary>Restarts a running runtime under the same per-target gate as deployments.</summary>
    public Task<bool> RestartRuntimeAsync(Guid appId, Guid deploymentTargetId, CancellationToken cancellationToken, bool replaceCompose = false)
        => turns.RunAsync(appId, deploymentTargetId, token => runtimeProcessManager.RestartAsync(appId, deploymentTargetId, token, replaceCompose), cancellationToken);

    /// <summary>The last lines of an app container's output.</summary>
    public Task<string?> ReadRuntimeLogsAsync(Guid appId, Guid deploymentTargetId, int lines, CancellationToken cancellationToken)
        => runtimeProcessManager.ReadLogsAsync(appId, deploymentTargetId, lines, cancellationToken);

    /// <summary>Stops a runtime without removing its files, under the same per-target gate as deployments.</summary>
    public Task<bool> PauseRuntimeAsync(Guid appId, Guid deploymentTargetId, CancellationToken cancellationToken)
        => turns.RunAsync(appId, deploymentTargetId, token => runtimeProcessManager.PauseAsync(appId, deploymentTargetId, token), cancellationToken);

    /// <summary>Starts a paused runtime again under the same per-target gate as deployments.</summary>
    public Task<bool> ResumeRuntimeAsync(Guid appId, Guid deploymentTargetId, CancellationToken cancellationToken)
        => turns.RunAsync(appId, deploymentTargetId, token => runtimeProcessManager.ResumeAsync(appId, deploymentTargetId, token), cancellationToken);

    public Task CleanupTargetAsync(Guid appId, Guid deploymentTargetId)
        => turns.InterruptAndRunAsync(appId, deploymentTargetId, async () =>
        {
            await runtimeProcessManager.StopAsync(appId, deploymentTargetId);
            runnerWorkspaceService.DeleteApplicationTarget(appId, deploymentTargetId);
            return true;
        });

    public Task CleanupApplicationAsync(Guid appId, Guid deploymentTargetId, MachineApplicationStorageCleanup storageCleanup)
        => turns.InterruptAndRunAsync(appId, deploymentTargetId, async () =>
        {
            await DeleteApplicationAsync(appId, deploymentTargetId, storageCleanup);
            return true;
        });

    private async Task DeleteApplicationAsync(Guid appId, Guid deploymentTargetId, MachineApplicationStorageCleanup storageCleanup)
    {
        await runtimeProcessManager.StopAsync(appId, deploymentTargetId);
        await storageCleanup.DeleteComposeVolumesAsync(appId);
        try { DeleteApplicationFiles(appId, deploymentTargetId); }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            // The app's runtime user (for example root or UID 33) may own files the Runner user cannot remove.
            try
            {
                foreach (var root in runnerWorkspaceService.GetApplicationCleanupRoots(appId, deploymentTargetId))
                    await storageCleanup.EmptyDirectoryAsync(root);
            }
            catch (InvalidOperationException helperError)
            {
                throw new InvalidOperationException($"{helperError.Message} First error: {error.Message}", error);
            }
            DeleteApplicationFiles(appId, deploymentTargetId);
        }
    }

    private void DeleteApplicationFiles(Guid appId, Guid deploymentTargetId)
    {
        runnerWorkspaceService.DeleteApplicationTarget(appId, deploymentTargetId);
        runnerWorkspaceService.DeleteApplicationStorage(appId);
    }
}
