using Automaton.Core.Models;
using Automaton.Core.Enums;
using Automaton.Runner.Console.Models;

namespace Automaton.Runner.Console.Services;

/// <summary>Adapts the application container runtime to the typed host relay.</summary>
public sealed class BrokeredApplicationContainerRuntime : IApplicationContainerRuntime, IStagedApplicationContainerRuntime, IScopedApplicationContainerRuntime, IApplicationContainerCleanupRuntime
{
    private readonly Func<HostContainerExecutionRequest, CancellationToken, Task<HostContainerExecutionResponse>> execute;
    private readonly Func<Task<RunnerInstallationProfile?>> loadProfile;

    public BrokeredApplicationContainerRuntime(HostContainerExecutionApiClient api, FileStorageService storage)
        : this(api.ExecuteAsync, storage.LoadInstallationProfileAsync)
    {
    }

    internal BrokeredApplicationContainerRuntime(
        Func<HostContainerExecutionRequest, CancellationToken, Task<HostContainerExecutionResponse>> execute,
        Func<Task<RunnerInstallationProfile?>> loadProfile)
        => (this.execute, this.loadProfile) = (execute, loadProfile);

    public Task<DockerImageIdentity> ResolveImageAsync(string image, CancellationToken cancellationToken = default)
    {
        return Task.FromException<DockerImageIdentity>(new InvalidOperationException("Brokered image resolution requires deployment context."));
    }

    public async Task RunBuildAsync(DockerBuildRequest request, IReadOnlyDictionary<string, string> environment, CancellationToken cancellationToken = default)
    {
        var context = request.Context ?? throw new InvalidOperationException("Brokered builds require deployment execution context.");
        var result = await execute(new()
        {
            OperationId = context.ExecutionAttemptId,
            Scope = await ScopeAsync(context.AppId, context.DeploymentTargetId, context.ExecutionAttemptId),
            Operation = HostContainerOperationKinds.RunBuild, RequestedImage = request.Image, Command = request.Command,
            TimeoutSeconds = request.TimeoutSeconds, Environment = environment
        }, cancellationToken);
        EnsureSuccess(result);
    }

    public async Task<DockerApplicationContainer> CreateApplicationAsync(DockerApplicationContainerRequest request, CancellationToken cancellationToken = default)
    {
        if (request.CandidateId == Guid.Empty)
            throw new InvalidOperationException("Brokered application creation requires a candidate identity.");
        if (request.Storage is null)
            throw new InvalidOperationException("Brokered application creation requires the declared storage semantics.");
        var scope = await ScopeAsync(request.AppId, request.DeploymentTargetId, Guid.Empty);
        var result = await execute(new()
        {
            // A fresh operation per call (the API client assigns it). The candidate ID is reused when a
            // missing container is recreated after a Runner restart, with current secrets, so it cannot be
            // the operation identity. Creation stays idempotent on the host through the candidate's name.
            OperationId = Guid.Empty,
            Scope = scope, Operation = HostContainerOperationKinds.CreateApplicationContainer,
            CandidateId = request.CandidateId, RequestedImage = request.Image, ContainerPort = request.ContainerPort,
            Command = request.Command, Storage = request.Storage, User = request.User,
            Environment = new Dictionary<string, string>(request.Secrets ?? new Dictionary<string, string>(), StringComparer.Ordinal)
        }, cancellationToken);
        EnsureSuccess(result);
        return new DockerApplicationContainer(result.ContainerId, result.ContainerName, new(request.Image, result.ResolvedImage));
    }

    public async Task<DockerApplicationContainer> CreateComposeProjectAsync(
        Guid appId,
        Guid deploymentTargetId,
        Guid candidateId,
        ApplicationContract contract,
        Guid? deploymentAttemptId = null,
        CancellationToken cancellationToken = default)
    {
        var compose = contract.Compose ?? throw new InvalidOperationException("A managed Compose deployment is required.");
        var result = await execute(new()
        {
            OperationId = candidateId,
            Scope = await ScopeAsync(appId, deploymentTargetId, deploymentAttemptId ?? Guid.Empty),
            Operation = HostContainerOperationKinds.ApplyComposeProject,
            CandidateId = candidateId,
            Compose = compose
        }, cancellationToken);
        EnsureSuccess(result);
        if (!HostContainerRuntimeValidation.IsContainerId(result.ContainerId) || result.HostPort is not > 0)
            throw new InvalidOperationException("Docker Compose did not return a public runtime endpoint.");
        var service = compose.Services.Single(item => item.Name == compose.PublicService);
        return new(result.ContainerId, result.ContainerId,
            new(service.Image, result.ResolvedImage), result.HostPort, result.HostAddress);
    }

    public Task<DockerApplicationContainer?> InspectComposeProjectAsync(
        Guid appId, Guid deploymentTargetId, Guid candidateId, ApplicationContract contract, CancellationToken cancellationToken = default)
        => ExecuteExistingComposeAsync(HostContainerOperationKinds.InspectComposeProject, appId, deploymentTargetId, candidateId, contract, cancellationToken);

    public async Task<DockerApplicationContainer> StartComposeProjectAsync(
        Guid appId, Guid deploymentTargetId, Guid candidateId, ApplicationContract contract, CancellationToken cancellationToken = default)
        => await ExecuteExistingComposeAsync(HostContainerOperationKinds.StartComposeProject, appId, deploymentTargetId, candidateId, contract, cancellationToken)
            ?? throw new InvalidOperationException("The containers of the Compose app are missing.");

    private async Task<DockerApplicationContainer?> ExecuteExistingComposeAsync(
        string operation,
        Guid appId,
        Guid deploymentTargetId,
        Guid candidateId,
        ApplicationContract contract,
        CancellationToken cancellationToken)
    {
        var compose = contract.Compose ?? throw new InvalidOperationException("A managed Compose deployment is required.");
        var result = await execute(new()
        {
            OperationId = Guid.NewGuid(),
            Scope = await ScopeAsync(appId, deploymentTargetId, Guid.Empty),
            Operation = operation,
            CandidateId = candidateId,
            Compose = compose
        }, cancellationToken);
        EnsureSuccess(result);
        if (!result.Exists) return null;
        if (!HostContainerRuntimeValidation.IsContainerId(result.ContainerId) || result.HostPort is not > 0 && operation != HostContainerOperationKinds.InspectComposeProject)
            throw new InvalidOperationException("Docker Compose did not return a public runtime endpoint.");
        var service = compose.Services.Single(item => item.Name == compose.PublicService);
        return new(result.ContainerId, result.ContainerId,
            new(service.Image, result.ResolvedImage), result.HostPort, result.HostAddress, result.ComposeImages);
    }

    public async Task RemoveComposeProjectAsync(
        ApplicationContainerScope scope,
        Guid candidateId,
        CancellationToken cancellationToken = default)
    {
        EnsureSuccess(await execute(new()
        {
            OperationId = Guid.NewGuid(),
            Scope = await ScopeAsync(scope.AppId, scope.DeploymentTargetId, Guid.Empty),
            Operation = HostContainerOperationKinds.RemoveComposeProject,
            CandidateId = candidateId
        }, cancellationToken));
    }

    public Task StartApplicationAsync(string containerIdOrName, CancellationToken cancellationToken = default)
        => Task.FromException(new InvalidOperationException("Brokered existing-container operations require application scope."));

    public async Task<DockerApplicationContainer> StartApplicationAsync(DockerApplicationContainerRequest request, CancellationToken cancellationToken = default)
    {
        var created = await CreateApplicationAsync(request, cancellationToken);
        await StartApplicationAsync(new(request.AppId, request.DeploymentTargetId), created.Id, cancellationToken);
        return created;
    }

    public Task StopAndRemoveAsync(string containerIdOrName, CancellationToken cancellationToken = default)
        => Task.FromException(new InvalidOperationException("Brokered existing-container operations require application scope."));

    public Task<bool> IsRunningAsync(string containerIdOrName, CancellationToken cancellationToken = default)
        => Task.FromException<bool>(new InvalidOperationException("Brokered existing-container operations require application scope."));

    public Task<DockerContainerIdentity> InspectAsync(string containerIdOrName, CancellationToken cancellationToken = default)
    {
        return Task.FromException<DockerContainerIdentity>(new InvalidOperationException("Brokered existing-container operations require application scope."));
    }

    public Task<string> GetLogsAsync(string containerIdOrName, CancellationToken cancellationToken = default)
    {
        return Task.FromException<string>(new InvalidOperationException("Brokered existing-container operations require application scope."));
    }

    public async Task<ApplicationContainerStartResult> StartApplicationAsync(ApplicationContainerScope scope, string id, CancellationToken cancellationToken = default)
    {
        var result = await ExecuteExistingAsync(scope, HostContainerOperationKinds.StartContainer, id, cancellationToken);
        EnsureSuccess(result);
        return new(result.Running, result.HostAddress!, result.HostPort!.Value, result.ContainerPort!.Value);
    }

    public async Task<DockerContainerIdentity> InspectAsync(ApplicationContainerScope scope, string id, CancellationToken cancellationToken = default)
    {
        var result = await ExecuteExistingAsync(scope, HostContainerOperationKinds.InspectContainer, id, cancellationToken);
        EnsureSuccess(result);
        return new(result.ContainerId, result.Exists, result.Running, result.Labels, result.HostAddress, result.HostPort, result.ContainerPort, result.Restarting, result.RestartCount);
    }

    public async Task<bool> IsRunningAsync(ApplicationContainerScope scope, string id, CancellationToken cancellationToken = default)
    {
        var result = await ExecuteExistingAsync(scope, HostContainerOperationKinds.InspectContainer, id, cancellationToken);
        EnsureSuccess(result);
        return result.Running;
    }

    public async Task<string> GetLogsAsync(ApplicationContainerScope scope, string id, CancellationToken cancellationToken = default)
    {
        var result = await ExecuteExistingAsync(scope, HostContainerOperationKinds.GetContainerLogs, id, cancellationToken);
        EnsureSuccess(result); return result.Logs;
    }

    public async Task StopAndRemoveAsync(ApplicationContainerScope scope, string id, CancellationToken cancellationToken = default)
        => EnsureSuccess(await ExecuteExistingAsync(scope, HostContainerOperationKinds.RemoveContainer, id, cancellationToken));

    public async Task StopAsync(ApplicationContainerScope scope, string id, CancellationToken cancellationToken = default)
        => EnsureSuccess(await ExecuteExistingAsync(scope, HostContainerOperationKinds.StopContainer, id, cancellationToken));

    public async Task EnableAutoRestartAsync(ApplicationContainerScope scope, string id, CancellationToken cancellationToken = default)
        => EnsureSuccess(await ExecuteExistingAsync(scope, HostContainerOperationKinds.EnableAutoRestart, id, cancellationToken));

    public async Task RemoveTargetContainersAsync(ApplicationContainerScope application, CancellationToken cancellationToken = default)
    {
        var scope = await ScopeAsync(application.AppId, application.DeploymentTargetId, Guid.Empty);
        EnsureSuccess(await execute(new() { Scope = scope, Operation = HostContainerOperationKinds.RemoveTargetContainers }, cancellationToken));
    }

    private async Task<HostContainerExecutionResponse> ExecuteExistingAsync(ApplicationContainerScope application, string operation, string id, CancellationToken cancellationToken)
    {
        var scope = await ScopeAsync(application.AppId, application.DeploymentTargetId, Guid.Empty);
        return await execute(new() { Scope = scope, Operation = operation, ContainerId = id }, cancellationToken);
    }

    /// <summary>Raised until the Runner has connected to the server; start-up recovery treats it as "not yet", not as an error.</summary>
    internal const string IdentityRequiredMessage = "Machine Runner identity is required for brokered runtime operations.";

    private async Task<HostContainerScope> ScopeAsync(Guid appId, Guid targetId, Guid attemptId)
    {
        var profile = await loadProfile()
            ?? throw new InvalidOperationException("Runner installation profile is required for brokered runtime operations.");
        if (RunnerApplicationProfiles.Normalize(profile.ApplicationProfile) == RunnerApplicationProfiles.MachineManagement)
        {
            var configuredRunnerId = Environment.GetEnvironmentVariable("AUTOMATON_RUNNER_ID");
            if (!Guid.TryParse(configuredRunnerId, out var machineRunnerId) || machineRunnerId == Guid.Empty)
                throw new InvalidOperationException(IdentityRequiredMessage);
            return new(Guid.Empty, Guid.Empty, appId, targetId, attemptId, machineRunnerId);
        }

        throw new InvalidOperationException("Hosted container execution is retired. Assign a Management Runner to this app.");
    }

    private static void EnsureSuccess(HostContainerExecutionResponse result)
    {
        if (!result.Success) throw new InvalidOperationException($"Brokered host-container operation failed ({result.ErrorCode}): {result.Error}");
    }
}
