using System.Diagnostics;
using System.Text.Json;
using Automaton.Core.Enums;
using Automaton.Core.Models;
using Microsoft.Extensions.Logging;

namespace Automaton.Runner.Console.Services;

/// <summary>
/// Typed container boundary for the enrolled Machine Management Runner.
/// This service deliberately does not accept Docker arguments, host paths, or
/// network names from a caller.
/// </summary>
public sealed partial class HostContainerExecutionService
{
    private readonly Func<IReadOnlyList<string>, TimeSpan, CancellationToken, Task<InfrastructureCommandResponse>> executor;
    private readonly HostContainerBuildExecutor buildExecutor;
    private readonly HostContainerActionExecutor actionExecutor;
    private readonly HostContainerComposeProjectExecutor composeExecutor;
    private readonly RunnerWorkspaceService workspace;
    private readonly MachineWorkloadDiskAdmission diskAdmission;
    private readonly AppHostPortLedger portLedger;
    private readonly AppNetworkService appNetworks;

    public HostContainerExecutionService(
        InfrastructureCommandService infrastructureCommandService,
        ILogger<HostContainerExecutionService>? logger = null)
        : this((arguments, timeout, cancellationToken) => infrastructureCommandService.ExecuteTypedDockerAsync(arguments, timeout, cancellationToken), null, logger)
    {
    }

    internal HostContainerExecutionService(
        Func<IReadOnlyList<string>, TimeSpan, CancellationToken, Task<InfrastructureCommandResponse>> executor,
        MachineWorkloadDiskAdmission? diskAdmission = null,
        ILogger? logger = null)
    {
        this.executor = executor;
        workspace = new RunnerWorkspaceService();
        portLedger = AppHostPortLedger.ForWorkspace(workspace);
        appNetworks = new AppNetworkService(executor, runnerContainer: AppNetworkService.SelfContainer);
        this.diskAdmission = diskAdmission ?? new MachineWorkloadDiskAdmission();
        buildExecutor = new HostContainerBuildExecutor(executor);
        actionExecutor = new HostContainerActionExecutor(executor, workspace, appNetworks);
        composeExecutor = new HostContainerComposeProjectExecutor(executor, logger, appNetworks);
    }

    internal AppDataGate DataGate { get; set; } = new();

    /// <summary>Every Runner of this machine starts its apps through here, so this also covers apps of other Runners.</summary>
    public async Task<HostContainerExecutionResponse> ExecuteAsync(
        HostContainerExecutionRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.Operation is not (HostContainerOperationKinds.StartContainer or HostContainerOperationKinds.StartComposeProject or HostContainerOperationKinds.ApplyComposeProject))
            return await ExecuteAllowedAsync(request, cancellationToken);
        using var start = DataGate.TryBeginStart(request.Scope.AppId);
        return start is null ? Failure("restore_running", AppDataGate.RestoringText) : await ExecuteAllowedAsync(request, cancellationToken);
    }

    private async Task<HostContainerExecutionResponse> ExecuteAllowedAsync(
        HostContainerExecutionRequest request,
        CancellationToken cancellationToken)
    {
        var validationFailure = ValidateRequest(request)
            ?? ValidateRequiredResources(request)
            ?? ValidateRuntimeLimits(request)
            ?? CheckMachineDiskAdmission(request);
        if (validationFailure is not null) return validationFailure;

        if (request.Operation == HostContainerOperationKinds.ResolveImage)
            return await ResolveImageAsync(request, cancellationToken);

        if (request.Operation == HostContainerOperationKinds.RunBuild)
            return await buildExecutor.ExecuteAsync(request, cancellationToken);

        if (request.Operation is HostContainerOperationKinds.PrepareActionDependencies or HostContainerOperationKinds.ExecuteAction)
            return await actionExecutor.ExecuteAsync(request, cancellationToken);
        if (request.Operation == HostContainerOperationKinds.RemoveActionContainer)
            return await actionExecutor.RemoveAsync(request, cancellationToken);

        var error = HostContainerRuntimeValidation.Validate(request);
        if (error is not null)
            return Failure("invalid_request", error);
        if (request.Operation is HostContainerOperationKinds.ApplyComposeProject
            or HostContainerOperationKinds.InspectComposeProject or HostContainerOperationKinds.StartComposeProject
            or HostContainerOperationKinds.RemoveComposeProject)
            return await composeExecutor.ExecuteAsync(request, cancellationToken);
        if (request.Operation == HostContainerOperationKinds.RemoveTargetContainers)
        {
            var removed = await new HostContainerRuntimeCleanup(executor, ExecuteContainerOperationAsync)
                .ExecuteAsync(request, RuntimeLabels(request.Scope), cancellationToken);
            if (!removed.Success) return removed;
            portLedger.Release(request.Scope.AppId, request.Scope.DeploymentTargetId);
            try { await appNetworks.RemoveAsync(request.Scope.AppId, request.Scope.DeploymentTargetId, cancellationToken); }
            catch (InvalidOperationException ex) { return Failure("network_remove", ex.Message); }
            return removed;
        }
        return request.Operation == HostContainerOperationKinds.CreateApplicationContainer
            ? await CreateApplicationContainerAsync(request, cancellationToken)
            : await ExecuteContainerOperationAsync(request, cancellationToken);

    }

    private static HostContainerExecutionResponse? ValidateRequest(HostContainerExecutionRequest request)
        => HostContainerRunnerAuthorization.Validate()
            ?? HostContainerRunnerAuthorization.ValidateScope(request)
            ?? ValidateOperation(request)
            ?? ValidateRequestedImage(request);

    private static HostContainerExecutionResponse? ValidateRequiredResources(HostContainerExecutionRequest request)
        => (request.Operation is HostContainerOperationKinds.RunBuild or HostContainerOperationKinds.CreateApplicationContainer
            or HostContainerOperationKinds.ApplyComposeProject
            or HostContainerOperationKinds.PrepareActionDependencies or HostContainerOperationKinds.ExecuteAction)
            && !HasTrustedResources(request.Resources)
                ? Failure("trusted_mapping_unavailable", "The trusted application resource mapping is unavailable.")
                : null;

    private static HostContainerExecutionResponse? ValidateRuntimeLimits(HostContainerExecutionRequest request)
    {
        if (request.Operation is not (HostContainerOperationKinds.RunBuild or HostContainerOperationKinds.CreateApplicationContainer
            or HostContainerOperationKinds.ApplyComposeProject
            or HostContainerOperationKinds.PrepareActionDependencies or HostContainerOperationKinds.ExecuteAction))
            return null;

        return request.SharedMemoryMb is >= 16 and <= 1024
            && request.DockerLogMaxSizeMb is >= 1 and <= 1024
            && request.DockerLogMaxFiles is >= 1 and <= 20
            && (request.ContainerLimits is null || request.ContainerLimits.IsValid())
            && (request.Scope.MachineRunnerId == Guid.Empty || request.ContainerLimits is not null)
                ? null
                : Failure("trusted_policy_unavailable", "Valid server-derived CPU, memory, PID, and runtime limits are unavailable.");
    }

    private static bool RequiresDiskAdmission(string operation)
        => operation is HostContainerOperationKinds.ResolveImage or HostContainerOperationKinds.RunBuild
            or HostContainerOperationKinds.CreateApplicationContainer or HostContainerOperationKinds.ApplyComposeProject
            or HostContainerOperationKinds.PrepareActionDependencies or HostContainerOperationKinds.ExecuteAction;

    private HostContainerExecutionResponse? CheckMachineDiskAdmission(HostContainerExecutionRequest request)
    {
        if (request.Scope.MachineRunnerId == Guid.Empty || !RequiresDiskAdmission(request.Operation)) return null;
        try
        {
            diskAdmission.EnsureAvailable(workspace, request.MinimumFreeDiskMb ?? 0);
            return null;
        }
        catch (InvalidOperationException exception)
        {
            return Failure("machine_disk_reserve_unavailable", exception.Message);
        }
    }

    private static void AddWritablePathArguments(
        List<string> arguments,
        int sharedMemoryMb,
        int dockerLogMaxSizeMb,
        int dockerLogMaxFiles)
    {
        arguments.Add("--read-only");
        arguments.Add("--tmpfs");
        arguments.Add("/tmp:rw,nosuid,nodev,size=32m,mode=1777");
        arguments.Add("--shm-size");
        arguments.Add($"{sharedMemoryMb}m");
        arguments.Add("--log-driver");
        arguments.Add("local");
        arguments.Add("--log-opt");
        arguments.Add($"max-size={dockerLogMaxSizeMb}m");
        arguments.Add("--log-opt");
        arguments.Add($"max-file={dockerLogMaxFiles}");
    }

    private static HostContainerExecutionResponse? ValidateOperation(HostContainerExecutionRequest request)
        => request.Operation is HostContainerOperationKinds.ResolveImage
            or HostContainerOperationKinds.RunBuild
            or HostContainerOperationKinds.CreateApplicationContainer
            or HostContainerOperationKinds.ApplyComposeProject
            or HostContainerOperationKinds.InspectComposeProject
            or HostContainerOperationKinds.StartComposeProject
            or HostContainerOperationKinds.RemoveComposeProject
            or HostContainerOperationKinds.StartContainer
            or HostContainerOperationKinds.StopContainer
            or HostContainerOperationKinds.EnableAutoRestart
            or HostContainerOperationKinds.InspectContainer
            or HostContainerOperationKinds.GetContainerLogs
            or HostContainerOperationKinds.RemoveContainer
            or HostContainerOperationKinds.RemoveTargetContainers
            or HostContainerOperationKinds.PrepareActionDependencies
            or HostContainerOperationKinds.ExecuteAction
            or HostContainerOperationKinds.RemoveActionContainer
                ? null
                : Failure("operation", "The host-container operation is not supported.");

    private static HostContainerExecutionResponse? ValidateRequestedImage(HostContainerExecutionRequest request)
        => string.IsNullOrWhiteSpace(request.RequestedImage)
            && request.Operation is HostContainerOperationKinds.ResolveImage
                or HostContainerOperationKinds.RunBuild
                or HostContainerOperationKinds.CreateApplicationContainer
            ? Failure("image", "An image reference is required.")
            : null;

    private async Task<HostContainerExecutionResponse> ResolveImageAsync(
        HostContainerExecutionRequest request,
        CancellationToken cancellationToken)
    {
        var image = request.RequestedImage!;
        if (image.Any(char.IsWhiteSpace) || image.Contains('\0'))
            return Failure("image", "The image reference is invalid.");

        var pull = await executor(["docker", "pull", image], TimeSpan.FromSeconds(900), cancellationToken);
        if (!pull.Success)
            return Failure("image_pull", pull.Error);

        var inspect = await executor(["docker", "image", "inspect", "--format", "{{index .RepoDigests 0}}", image], TimeSpan.FromSeconds(900), cancellationToken);
        if (!inspect.Success)
            return Failure("image_inspect", inspect.Error);

        var resolved = inspect.Output.Trim();
        if (string.IsNullOrWhiteSpace(resolved) || !resolved.Contains("@sha256:", StringComparison.OrdinalIgnoreCase))
            return Failure("image_digest", "Docker did not return a repository RepoDigest.");

        return new HostContainerExecutionResponse
        {
            Success = true,
            RequestedImage = image,
            ResolvedImage = resolved
        };
    }

    private static bool HasTrustedResources(HostContainerResourceRef? resources)
        => resources is not null
            && resources.SourceKind == HostContainerResourceKinds.Source
            && resources.ArtifactKind == HostContainerResourceKinds.Artifact
            && resources.DataKind == HostContainerResourceKinds.ApplicationData;

    internal static bool HasExpectedVolumeLabels(string json, HostContainerScope scope)
        => HostContainerResourcePolicy.HasExpectedVolumeLabels(json, scope);

    private static HostContainerExecutionResponse Failure(string code, string error)
        => new() { ErrorCode = code, Error = error };
}
