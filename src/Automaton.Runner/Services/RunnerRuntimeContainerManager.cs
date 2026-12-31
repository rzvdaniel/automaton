using Polly;
using Polly.Retry;
using Automaton.Core.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Automaton.Runner.Console.Services;

/// <summary>
/// Manages managed application containers. The Runner owns lifecycle and
/// readiness; the application image owns the process and its HTTP behavior.
/// </summary>
public sealed class RunnerRuntimeContainerManager : IAppRuntimeProcessManager, IRuntimePortRefresher
{
    private readonly RunnerWorkspaceService workspace;
    private readonly RunnerRuntimeMetadataStore metadataStore;
    private readonly RunnerRuntimeNetworkPolicy networkPolicy;
    private readonly RunnerRuntimeRegistry registry;
    private readonly IApplicationContainerRuntime containers;
    private readonly ILogger<RunnerRuntimeContainerManager> logger;
    private readonly IRuntimeSecretSource? secretSource;
    private readonly Func<IAppRouteSwitch?>? routeSwitch;
    private readonly object gate = new();
    private readonly Dictionary<DeploymentRuntimeKey, ActiveContainer> active = [];
    private readonly HashSet<string> pendingReconciliation = new(StringComparer.OrdinalIgnoreCase);
    private readonly AppTurns turns;
    private readonly CancellationTokenSource reconciliationCts = new();
    private int disposed;
    private volatile bool acceptingLifecycleWork;
    private Task? reconciliationTask;

    public RunnerRuntimeContainerManager(
        RunnerWorkspaceService workspace,
        RunnerRuntimeRegistry registry,
        IApplicationContainerRuntime containers,
        ILogger<RunnerRuntimeContainerManager> logger,
        IRuntimeSecretSource? secretSource = null,
        Func<IAppRouteSwitch?>? routeSwitch = null)
    {
        turns = new(RetryNow);
        this.routeSwitch = routeSwitch;
        this.secretSource = secretSource;
        this.workspace = workspace;
        metadataStore = new RunnerRuntimeMetadataStore(workspace);
        this.registry = registry;
        networkPolicy = new RunnerRuntimeNetworkPolicy(registry, AppHostPortLedger.ForWorkspace(workspace));
        this.containers = containers;
        this.logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        acceptingLifecycleWork = true;
        // Brokered runtimes depend on the authenticated Hub connection. Defer
        // their startup recovery until the connection is available.
        var deferReconciliation = containers is IScopedApplicationContainerRuntime;
        foreach (var metadataPath in workspace.EnumerateDeploymentMetadataPaths())
        {
            if (deferReconciliation)
            {
                lock (gate) pendingReconciliation.Add(metadataPath);
                continue;
            }
            try
            {
                lock (gate) pendingReconciliation.Add(metadataPath);
                await ReconcileMetadataAsync(metadataPath, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not reconcile managed application container metadata from {MetadataPath}", metadataPath);
            }
        }
        if (pendingReconciliation.Count > 0)
            reconciliationTask = Task.Run(() => RetryPendingReconciliationUntilCompleteAsync(reconciliationCts.Token), CancellationToken.None);
    }

    internal bool IsRecoveryPending(Guid appId, Guid targetId)
    {
        var path = metadataStore.GetPath(appId, targetId);
        lock (gate) return pendingReconciliation.Contains(path) && File.Exists(path);
    }

    private async Task ReconcileMetadataAsync(string metadataPath, CancellationToken cancellationToken)
    {
        if (await ReadExistingMetadataAsync(metadataPath, cancellationToken) is not { } known)
        {
            lock (gate) pendingReconciliation.Remove(metadataPath);
            return;
        }
        var (appId, targetId) = ParseDeploymentIdentifiers(known);
        await turns.TryRetryAsync(appId, targetId, async token =>
        {
            lock (gate) if (!pendingReconciliation.Contains(metadataPath)) return;
            if (await ReadExistingMetadataAsync(metadataPath, token) is { } metadata)
                await ReconcileMetadataAsync(metadata, appId, targetId, token);
            lock (gate) pendingReconciliation.Remove(metadataPath);
        }, cancellationToken);
    }

    private async Task ReconcileMetadataAsync(RunnerRuntimeDeploymentMetadata metadata, Guid appId, Guid targetId, CancellationToken cancellationToken)
    {
        var currentIsOci = RunnerRuntimeMetadataPolicy.IsOciContainer(metadata);
        var candidateIsOci = RunnerRuntimeMetadataPolicy.IsOciCandidate(metadata.Candidate);
        if (!candidateIsOci && !currentIsOci) return;
        if (await ReconcileCandidateAsync(metadata, appId, targetId, currentIsOci, cancellationToken)) return;
        await ReconcileCurrentContainerAsync(metadata, appId, targetId, currentIsOci, cancellationToken);
    }

    private static (Guid AppId, Guid TargetId) ParseDeploymentIdentifiers(RunnerRuntimeDeploymentMetadata metadata)
    {
        if (!Guid.TryParse(metadata.AppId, out var appId)
            || !Guid.TryParse(metadata.DeploymentTargetId, out var targetId))
            throw new InvalidOperationException("Runtime deployment metadata contains invalid identifiers.");
        return (appId, targetId);
    }

    private async Task<bool> ReconcileCandidateAsync(
        RunnerRuntimeDeploymentMetadata metadata,
        Guid appId,
        Guid targetId,
        bool currentIsOci,
        CancellationToken cancellationToken)
    {
        var candidate = metadata.Candidate;
        if (!RunnerRuntimeMetadataPolicy.IsOciCandidate(candidate) || candidate is null) return false;
        if (RunnerRuntimeMetadataPolicy.HasComposeMetadata(candidate) && string.IsNullOrWhiteSpace(candidate.ContainerId))
        {
            if (candidate.ComposeCandidateId is null)
                throw new InvalidOperationException("Compose candidate recovery requires the typed project runtime and candidate identity.");
            var missing = new DockerContainerIdentity(string.Empty, false, false, new Dictionary<string, string>());
            await DiscardInvalidCandidateAsync(metadata, candidate, missing, appId, targetId, cancellationToken);
            return false;
        }
        var identity = await InspectAsync(appId, targetId, candidate.ContainerId ?? candidate.ContainerName!, cancellationToken);
        if (await PromoteReconciledCandidateAsync(metadata, candidate, identity, appId, targetId, currentIsOci, cancellationToken))
            return true;
        await DiscardInvalidCandidateAsync(metadata, candidate, identity, appId, targetId, cancellationToken);
        return false;
    }

    private async Task<bool> PromoteReconciledCandidateAsync(
        RunnerRuntimeDeploymentMetadata metadata,
        RunnerRuntimeDeploymentMetadata candidate,
        DockerContainerIdentity identity,
        Guid appId,
        Guid targetId,
        bool currentIsOci,
        CancellationToken cancellationToken)
    {
        if (!identity.Exists || !identity.Running || !RunnerRuntimeMetadataPolicy.HasExpectedIdentity(identity, appId, targetId)
            || !string.Equals(candidate.State, RuntimeReadinessState.Ready, StringComparison.Ordinal))
            return false;
        cancellationToken = CancellationToken.None;
        if (identity.HostPort is > 0) { candidate.EffectivePort = identity.HostPort; candidate.EffectiveHost = NetworkHost(identity.HostAddress); }
        var promoted = metadataStore.Clone(candidate);
        promoted.Candidate = null;
        promoted.State = RuntimeReadinessState.Ready;
        Register(appId, targetId, identity.Id, promoted.ContainerName, promoted.EffectivePort, promoted.ComposeCandidateId, promoted.EffectiveHost);
        if (routeSwitch?.Invoke() is { } gateway) await gateway.WaitUntilSwitchedAsync(cancellationToken);
        await RemovePreviousCandidateContainerAsync(metadata, candidate, appId, targetId, currentIsOci, cancellationToken);
        await metadataStore.WriteAsync(promoted, cancellationToken);
        return true;
    }

    private async Task RemovePreviousCandidateContainerAsync(
        RunnerRuntimeDeploymentMetadata metadata,
        RunnerRuntimeDeploymentMetadata candidate,
        Guid appId,
        Guid targetId,
        bool currentIsOci,
        CancellationToken cancellationToken)
    {
        if (!currentIsOci || string.IsNullOrWhiteSpace(metadata.ContainerId)
            || string.Equals(metadata.ContainerId, candidate.ContainerId, StringComparison.Ordinal)) return;
        if (metadata.ComposeCandidateId is Guid composeCandidateId)
        {
            try
            {
                await containers.RemoveComposeProjectAsync(new(appId, targetId), composeCandidateId, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not remove previous managed Compose project {CandidateId}.", composeCandidateId);
            }
            return;
        }
        var previous = await InspectAsync(appId, targetId, metadata.ContainerId, cancellationToken);
        if (previous.Exists && RunnerRuntimeMetadataPolicy.HasExpectedIdentity(previous, appId, targetId))
            await StopAndRemoveAsync(appId, targetId, previous.Id, CancellationToken.None);
        else
            logger.LogWarning("Preserving previous runtime container {ContainerId} because its Automaton ownership labels could not be verified.", metadata.ContainerId);
    }

    private async Task DiscardInvalidCandidateAsync(
        RunnerRuntimeDeploymentMetadata metadata,
        RunnerRuntimeDeploymentMetadata candidate,
        DockerContainerIdentity identity,
        Guid appId,
        Guid targetId,
        CancellationToken cancellationToken)
    {
        if (candidate.ComposeCandidateId is Guid composeCandidateId)
        {
            await containers.RemoveComposeProjectAsync(new(appId, targetId), composeCandidateId, CancellationToken.None);
        }
        else if (identity.Exists && !RunnerRuntimeMetadataPolicy.HasExpectedIdentity(identity, appId, targetId))
            throw new InvalidOperationException($"Refusing to reconcile candidate container '{candidate.ContainerId}' without verified Automaton ownership labels.");
        else if (identity.Exists)
        {
            logger.LogWarning("Discarding an uncommitted managed runtime candidate {ContainerId}.", candidate.ContainerId);
            try
            {
                await StopAndRemoveAsync(appId, targetId, identity.Id, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not remove invalid managed runtime candidate {ContainerId}; retaining metadata for retry.", identity.Id);
                throw;
            }
        }
        metadata.Candidate = null;
        await metadataStore.WriteAsync(metadata, cancellationToken);
    }

    private async Task ReconcileCurrentContainerAsync(
        RunnerRuntimeDeploymentMetadata metadata,
        Guid appId,
        Guid targetId,
        bool currentIsOci,
        CancellationToken cancellationToken)
    {
        if (!currentIsOci || string.IsNullOrWhiteSpace(metadata.ContainerId)) return;
        if (metadata.ReplaceContainers)
        {
            ThrowWhenHeld(appId, targetId);
            using var replacing = DataGate.BeginStart(appId);
            try { await RemoveContainersAsync(appId, targetId); }
            catch (Exception ex)
            {
                registry.MarkFailed(appId, targetId, ex.Message);
                throw;
            }
            await RecreateAsync(metadata, appId, targetId, cancellationToken);
            return;
        }
        var identity = await InspectAsync(appId, targetId, metadata.ContainerId, cancellationToken);
        var replacementInterrupted = metadata is { ComposeCandidateId: not null, State: RuntimeReadinessState.Starting };
        if (identity.Exists && identity.Running && !replacementInterrupted && RunnerRuntimeMetadataPolicy.HasExpectedIdentity(identity, appId, targetId))
        {
            if (identity.HostPort is > 0) { metadata.EffectivePort = identity.HostPort; metadata.EffectiveHost = NetworkHost(identity.HostAddress); }
            MarkReadyAfterInterruptedStart(metadata);
            await metadataStore.WriteAsync(metadata, cancellationToken);
            Register(appId, targetId, identity.Id, metadata.ContainerName, metadata.EffectivePort, metadata.ComposeCandidateId, metadata.EffectiveHost);
            // Containers made before the restart policy existed get it here, so an upgraded server is covered without a redeploy.
            if (metadata.ComposeCandidateId is null) await EnableAutoRestartAsync(appId, targetId, identity.Id);
            return;
        }
        if (identity.Exists)
        {
            if (!RunnerRuntimeMetadataPolicy.HasExpectedIdentity(identity, appId, targetId))
            {
                // Never remove or replace a container that is not ours to manage.
                var message = "The container does not have the expected Automaton ownership labels, so it was left alone.";
                logger.LogWarning("Preserving container {ContainerId} for {AppId}/{TargetId}: {Message}", metadata.ContainerId, appId, targetId, message);
                registry.MarkFailed(appId, targetId, message);
                return;
            }
            ThrowWhenHeld(appId, targetId);
            using var start = DataGate.BeginStart(appId);
            await StartStoppedContainerAsync(metadata, identity, appId, targetId, cancellationToken);
            return;
        }
        ThrowWhenHeld(appId, targetId);
        logger.LogWarning("Container {ContainerId} is missing; starting the runtime again from its deployed files.", metadata.ContainerId);
        await RecreateAsync(metadata, appId, targetId, cancellationToken);
    }

    private async Task RecreateAsync(RunnerRuntimeDeploymentMetadata metadata, Guid appId, Guid targetId, CancellationToken cancellationToken)
    {
        if (!workspace.RuntimeArtifactExists(metadata.ArtifactRoot))
        {
            registry.MarkFailed(appId, targetId, "The container and the deployed files are missing.");
            return;
        }
        try
        {
            await ApplyCoreAsync(appId, targetId, RunnerRuntimeMetadataPolicy.CreateApplicationContract(metadata), cancellationToken,
                metadata.ArtifactRoot, metadata.ComposeCandidateId is null ? metadata.CandidateId : Guid.NewGuid());
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            registry.MarkFailed(appId, targetId, ex.Message);
            throw;
        }
    }

    /// <summary>Why an app must stay stopped for now (its data is being restored, or is incomplete), or null.</summary>
    internal Func<Guid, string?> StartHold { get; set; } = _ => null;

    internal AppDataGate DataGate { get; set; } = new();

    /// <summary>Called when an app runs, whoever started it.</summary>
    internal Action<Guid> AppServes { get; set; } = _ => { };

    private void ThrowWhenHeld(Guid appId, Guid targetId)
    {
        if (StartHold(appId) is not { } reason) return;
        registry.MarkFailed(appId, targetId, reason);
        throw new InvalidOperationException(reason);
    }

    /// <summary>The Runner stopped while it replaced this container, which serves again: a restart or a move needs "ready".</summary>
    private static void MarkReadyAfterInterruptedStart(RunnerRuntimeDeploymentMetadata metadata)
    {
        if (metadata.State == RuntimeReadinessState.Starting) metadata.State = RuntimeReadinessState.Ready;
    }

    /// <summary>
    /// An owned container that Docker stopped (a host reboot, `restart: no`) is started again, not recreated:
    /// recreating needs the stopped container removed, which loses it when the new one cannot start.
    /// </summary>
    private async Task StartStoppedContainerAsync(
        RunnerRuntimeDeploymentMetadata metadata,
        DockerContainerIdentity identity,
        Guid appId,
        Guid targetId,
        CancellationToken cancellationToken)
    {
        try
        {
            logger.LogInformation("Starting stopped container {ContainerId} of {AppId}/{TargetId}.", identity.Id, appId, targetId);
            int? port;
            string? host = null;
            if (metadata.ComposeCandidateId is Guid project)
            {
                var started = await containers.StartComposeProjectAsync(
                    appId, targetId, project, RunnerRuntimeMetadataPolicy.CreateApplicationContract(metadata), cancellationToken);
                (port, host) = (started.HostPort, NetworkHost(started.HostAddress));
            }
            else if (containers is IScopedApplicationContainerRuntime scoped)
            {
                var started = await scoped.StartApplicationAsync(new(appId, targetId), identity.Id, cancellationToken);
                port = started.HostPort;
                host = NetworkHost(started.HostAddress);
            }
            else
            {
                await ((IStagedApplicationContainerRuntime)containers).StartApplicationAsync(identity.Id, cancellationToken);
                port = (await InspectAsync(appId, targetId, identity.Id, cancellationToken)).HostPort ?? metadata.EffectivePort;
            }
            if (port is not > 0) throw new InvalidOperationException("The started container has no published port.");
            // Docker assigns a new host port when a container starts again; the log sink and routes follow it.
            metadata.EffectivePort = port;
            metadata.EffectiveHost = host;
            MarkReadyAfterInterruptedStart(metadata);
            await metadataStore.WriteAsync(metadata, cancellationToken);
            Register(appId, targetId, identity.Id, metadata.ContainerName, port, metadata.ComposeCandidateId, host);
            if (metadata.ComposeCandidateId is null) await EnableAutoRestartAsync(appId, targetId, identity.Id);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            registry.MarkFailed(appId, targetId, $"The runtime could not be started: {ex.Message}");
            throw;
        }
    }

    public async Task<int?> RefreshPortAsync(Guid appId, Guid deploymentTargetId, int failedPort, CancellationToken cancellationToken)
    {
        ActiveContainer? current;
        lock (gate) active.TryGetValue(new DeploymentRuntimeKey(appId, deploymentTargetId), out current);
        if (current is null || current.ComposeCandidateId is not null) return null;
        try
        {
            var identity = await InspectAsync(appId, deploymentTargetId, current.ContainerId, cancellationToken);
            if (!identity.Exists || !identity.Running || identity.HostPort is not > 0 || identity.HostPort == failedPort
                || !RunnerRuntimeMetadataPolicy.HasExpectedIdentity(identity, appId, deploymentTargetId)) return null;
            await turns.RunIfFreeAsync(appId, deploymentTargetId, () => SavePortAsync(current, identity, cancellationToken));
            logger.LogInformation("Container {ContainerId} of {AppId}/{TargetId} moved to host port {Port}.", current.ContainerId, appId, deploymentTargetId, identity.HostPort);
            return identity.HostPort;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Could not refresh the port of {AppId}/{TargetId}.", appId, deploymentTargetId);
            return null;
        }
    }

    private async Task SavePortAsync(ActiveContainer container, DockerContainerIdentity identity, CancellationToken cancellationToken)
    {
        var (appId, targetId) = (container.AppId, container.TargetId);
        lock (gate)
            if (!active.TryGetValue(new DeploymentRuntimeKey(appId, targetId), out var now) || now.ContainerId != container.ContainerId) return;
        var metadata = await ReadExistingMetadataAsync(metadataStore.GetPath(appId, targetId), cancellationToken);
        if (metadata is not null && metadata.ContainerId == container.ContainerId)
        {
            metadata.EffectivePort = identity.HostPort;
            metadata.EffectiveHost = NetworkHost(identity.HostAddress);
            await metadataStore.WriteAsync(metadata, cancellationToken);
        }
        Register(appId, targetId, container.ContainerId, container.ContainerName, identity.HostPort, host: NetworkHost(identity.HostAddress));
    }

    private const int ProbeBatchSize = 10;
    internal int ProbedRestartCountEntries { get { lock (gate) return probedRestartCounts.Count; } }
    internal TimeSpan ProbeInterval { get; set; } = TimeSpan.FromMinutes(2);
    private DateTimeOffset nextProbe = DateTimeOffset.MinValue;
    private int probeOffset;
    private readonly Dictionary<DeploymentRuntimeKey, int> probedRestartCounts = [];

    /// <summary>
    /// A container Docker keeps restarting (a crash loop) is reported failed, and live again once it stays up.
    /// Bounded: at most <see cref="ProbeBatchSize"/> containers every <see cref="ProbeInterval"/>, taken in turn, called
    /// from the heartbeat. Compose runtimes are not probed, and neither are brokered runtimes (the host health report covers them).
    /// </summary>
    public async Task ProbeRestartingAsync(CancellationToken cancellationToken)
    {
        // A brokered Runner would queue every probe as a database operation; the host (Machine Management) Runner reports
        // crash-looping app containers in its health report instead.
        if (containers is BrokeredApplicationContainerRuntime) return;
        ActiveContainer[] batch;
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (now < nextProbe) return;
            nextProbe = now + ProbeInterval;
            var all = active.Values.Where(item => item.ComposeCandidateId is null).OrderBy(item => item.AppId).ThenBy(item => item.TargetId).ToArray();
            var live = all.Select(item => new DeploymentRuntimeKey(item.AppId, item.TargetId)).ToHashSet();
            foreach (var stale in probedRestartCounts.Keys.Where(k => !live.Contains(k)).ToArray()) probedRestartCounts.Remove(stale);
            if (all.Length == 0) return;
            probeOffset %= all.Length;
            batch = all.Skip(probeOffset).Take(ProbeBatchSize).ToArray();
            probeOffset += batch.Length;
        }
        foreach (var item in batch)
        {
            try
            {
                var identity = await InspectAsync(item.AppId, item.TargetId, item.ContainerId, cancellationToken);
                if (!identity.Exists) continue;
                // Docker resets its restart delay once a container ran 10 s, so a slow crash is seen as running: the count catches it.
                var key = new DeploymentRuntimeKey(item.AppId, item.TargetId);
                bool countedRestart;
                lock (gate)
                {
                    countedRestart = probedRestartCounts.TryGetValue(key, out var last) && identity.RestartCount > last;
                    probedRestartCounts[key] = identity.RestartCount;
                }
                if (identity.Restarting || countedRestart) registry.MarkFailed(item.AppId, item.TargetId, "The app keeps crashing and Docker keeps restarting it.");
                else if (identity.Running) registry.MarkRecovered(item.AppId, item.TargetId);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Could not probe container {ContainerId} of {AppId}/{TargetId}.", item.ContainerId, item.AppId, item.TargetId);
            }
        }
    }

    private readonly HashSet<DeploymentRuntimeKey> notMoved = [];
    private int moving;

    /// <summary>Moves one app an older Runner started on the default network to its own network by the normal restart.</summary>
    public async Task<bool> MoveNextToAppNetworkAsync(
        bool networksActive, Func<Guid, Guid, Func<CancellationToken, Task>, CancellationToken, Task<bool>> exclusive, CancellationToken cancellationToken)
    {
        if (!networksActive || Interlocked.Exchange(ref moving, 1) == 1) return false;
        try
        {
            DeploymentRuntimeKey? next = null;
            lock (gate)
                foreach (var registration in registry.Snapshot().Where(r => r.Host is null))
                {
                    var key = new DeploymentRuntimeKey(registration.AppId, registration.DeploymentTargetId);
                    if (active.ContainsKey(key) && !notMoved.Contains(key)) { next = key; break; }
                }
            if (next is not { } app) return false;
            using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, reconciliationCts.Token);
            var moved = false;
            await exclusive(app.AppId, app.DeploymentTargetId, async token => moved = await turns.RunAsync(app.AppId, app.DeploymentTargetId, turn => MoveAsync(app, turn), token), stopping.Token);
            return moved;
        }
        finally { Volatile.Write(ref moving, 0); }
    }

    private async Task<bool> MoveAsync(DeploymentRuntimeKey app, CancellationToken cancellationToken)
    {
        // Not a failed move: it is tried again after the restore.
        using var start = DataGate.TryBeginStart(app.AppId, [], out _);
        if (start is null) return false;
        string reason;
        try
        {
            if (await RestartCoreAsync(app.AppId, app.DeploymentTargetId, cancellationToken, replaceCompose: true, move: true))
            {
                if (registry.TryGet(app.AppId, app.DeploymentTargetId, out var registration) && registration.Host is not null) return true;
                reason = "it started on the shared network again";
            }
            else reason = "it is not ready to be replaced";
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not move {AppId}/{TargetId} to its own network.", app.AppId, app.DeploymentTargetId);
            reason = ex.Message;
        }
        ActiveContainer? current;
        lock (gate)
        {
            notMoved.Add(app);
            active.TryGetValue(app, out current);
        }
        var text = $"Could not move the app to its own network: {reason}";
        if (current is not null && await IsRunningAsync(app.AppId, app.DeploymentTargetId, current.ContainerId, cancellationToken))
            registry.SetNotice(app.AppId, app.DeploymentTargetId, text);
        else
            registry.MarkFailed(app.AppId, app.DeploymentTargetId, text);
        return false;
    }

    /// <summary>The live container only; best effort, because the Runner start-up reconcile is the backup.</summary>
    private async Task EnableAutoRestartAsync(Guid appId, Guid targetId, string containerId)
    {
        if (containers is not IScopedApplicationContainerRuntime scoped) return;
        try { await scoped.EnableAutoRestartAsync(new(appId, targetId), containerId, CancellationToken.None); }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not set the restart policy of container {ContainerId} of {AppId}/{TargetId}.", containerId, appId, targetId);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        acceptingLifecycleWork = false;
        reconciliationCts.Cancel();
        if (reconciliationTask is not null)
            await reconciliationTask.WaitAsync(cancellationToken);
        lock (gate)
        {
            foreach (var runtime in active.Values)
                registry.Remove(runtime.AppId, runtime.TargetId);
            active.Clear();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        reconciliationCts.Cancel();
        reconciliationCts.Dispose();
    }

    public Task<RuntimeApplyResult> ApplyAsync(
        Guid appId,
        Guid deploymentTargetId,
        ApplicationContract contract,
        CancellationToken cancellationToken = default,
        string? artifactRoot = null,
        Guid? candidateId = null,
        Guid? deploymentAttemptId = null)
        => turns.RunAsync(appId, deploymentTargetId, token => ApplyCoreAsync(
            appId, deploymentTargetId, contract, token, artifactRoot, candidateId, deploymentAttemptId), cancellationToken);

    private async Task<RuntimeApplyResult> ApplyCoreAsync(
        Guid appId,
        Guid deploymentTargetId,
        ApplicationContract contract,
        CancellationToken cancellationToken,
        string? artifactRoot = null,
        Guid? candidateId = null,
        Guid? deploymentAttemptId = null)
    {
        RunnerRuntimeMetadataPolicy.ValidateApplyRequest(contract, acceptingLifecycleWork);
        var metadataPath = metadataStore.GetPath(appId, deploymentTargetId);
        var previous = await ReadExistingMetadataAsync(metadataPath, cancellationToken);
        if (RunnerRuntimeMetadataPolicy.IsStoppedContract(contract))
            return await StopConfiguredRuntimeAsync(appId, deploymentTargetId, contract, cancellationToken);

        using var start = DataGate.BeginStart(appId);
        var attempt = await PrepareRuntimeCandidateAsync(
            appId, deploymentTargetId, contract, previous, metadataPath, artifactRoot, candidateId, deploymentAttemptId, cancellationToken);
        var result = await StartAndPromoteCandidateAsync(attempt, previous, cancellationToken);
        lock (gate) pendingReconciliation.Remove(metadataPath);
        return result;
    }

    /// <summary>
    /// Replaces the running container with a new one from a copy of the deployed files, using the normal
    /// start, readiness and promotion path; the old container keeps serving until the new one is ready (except for `runtime.update: stop-first` and Compose apps with volumes, which stop it first).
    /// The copy gets a fresh candidate identity because brokered hosts name (and reuse) containers by it.
    /// Compose runtimes receive no app secrets, so they are left alone unless <paramref name="replaceCompose"/> (changed data grants).
    /// </summary>
    public Task<bool> RestartAsync(Guid appId, Guid deploymentTargetId, CancellationToken cancellationToken, bool replaceCompose = false)
        => turns.RunAsync(appId, deploymentTargetId, token => RestartNowAsync(appId, deploymentTargetId, token, replaceCompose), cancellationToken);

    private async Task<bool> RestartNowAsync(Guid appId, Guid deploymentTargetId, CancellationToken cancellationToken, bool replaceCompose)
    {
        // Outside the try: an app that waits for its restore has not failed.
        using var start = DataGate.TryBeginStart(appId, [], out var reason);
        if (start is null)
            return replaceCompose && await ReplaceAfterRestoreAsync(appId, deploymentTargetId, reason!, cancellationToken) ? true : throw new InvalidOperationException(reason);
        try { return await RestartCoreAsync(appId, deploymentTargetId, cancellationToken, replaceCompose); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            registry.MarkFailed(appId, deploymentTargetId, $"The restart failed: {error.Message}");
            throw;
        }
    }

    /// <summary>Removes the old containers now, so access to another app's data that was taken away cannot come back with them.</summary>
    private async Task<bool> ReplaceAfterRestoreAsync(Guid appId, Guid targetId, string reason, CancellationToken cancellationToken)
    {
        var path = metadataStore.GetPath(appId, targetId);
        var metadata = await ReadExistingMetadataAsync(path, cancellationToken);
        if (metadata is not { State: RuntimeReadinessState.Ready, ComposeCandidateId: not null, Candidate: null or { State: RuntimeReadinessState.Failed } }
            || string.IsNullOrWhiteSpace(metadata.ContainerId) || !workspace.RuntimeArtifactExists(metadata.ArtifactRoot)) return false;
        var contract = await ContractWithRunningImagesAsync(appId, targetId, metadata, move: false, cancellationToken);
        metadata.ComposeJson = RunnerRuntimeMetadataPolicy.SerializeCompose(contract.Compose);
        metadata.ReplaceContainers = true;
        await metadataStore.WriteAsync(metadata, cancellationToken);
        try { await RemoveContainersAsync(appId, targetId); }
        catch (Exception ex) { logger.LogWarning(ex, "The old containers of {AppId}/{TargetId} could not be removed yet; this is tried again.", appId, targetId); }
        registry.MarkFailed(appId, targetId, reason);
        lock (gate)
        {
            pendingReconciliation.Add(path);
            reconciliationTask = Task.WhenAll(reconciliationTask ?? Task.CompletedTask,
                Task.Run(() => RetryPendingReconciliationUntilCompleteAsync(reconciliationCts.Token), CancellationToken.None));
        }
        return true;
    }

    private async Task<bool> RestartCoreAsync(Guid appId, Guid deploymentTargetId, CancellationToken cancellationToken, bool replaceCompose, bool move = false)
    {
        var metadata = await ReadExistingMetadataAsync(metadataStore.GetPath(appId, deploymentTargetId), cancellationToken);
        // A runtime left "starting" by an interrupted start has no container; a restart recovers it.
        var stuckStarting = metadata is { State: RuntimeReadinessState.Starting } && string.IsNullOrWhiteSpace(metadata.ContainerId);
        var running = metadata is { State: RuntimeReadinessState.Ready };
        if (HasNoContainerRuntime(metadata)) return true;
        if (metadata is null || !(stuckStarting || running)) return false;
        // A running Compose runtime gets no app secrets and is left alone: that is not a failed restart.
        if (metadata.ComposeCandidateId is not null && running && !replaceCompose) return true;
        if (metadata.Candidate is not (null or { State: RuntimeReadinessState.Failed })
            || running && string.IsNullOrWhiteSpace(metadata.ContainerId)
            || !workspace.RuntimeArtifactExists(metadata.ArtifactRoot))
            return false;
        var contract = await ContractWithRunningImagesAsync(appId, deploymentTargetId, metadata, move, cancellationToken);
        var candidateId = Guid.NewGuid();
        var artifact = workspace.GetAppRuntimeCandidateApplicationDirectory(appId, deploymentTargetId, candidateId);
        try
        {
            RunnerWorkspaceService.CopyRuntimeArtifact(metadata.ArtifactRoot!, artifact);
            await ApplyCoreAsync(appId, deploymentTargetId, contract,
                cancellationToken, artifact, candidateId);
        }
        catch
        {
            var warnings = new List<string>();
            RunnerWorkspaceService.TryDeletePreviousRuntimeArtifact(
                workspace.GetAppRuntimeCandidateDirectory(appId, deploymentTargetId, candidateId), warnings);
            throw;
        }
        return true;
    }

    /// <summary>A Compose app starts again with the images it runs, because its tags may point to newer versions by now.</summary>
    private async Task<ApplicationContract> ContractWithRunningImagesAsync(
        Guid appId, Guid targetId, RunnerRuntimeDeploymentMetadata metadata, bool move, CancellationToken cancellationToken)
    {
        var contract = RunnerRuntimeMetadataPolicy.CreateApplicationContract(metadata);
        if (contract.Compose is null || metadata.ComposeCandidateId is not Guid project) return contract;
        try
        {
            var running = await containers.InspectComposeProjectAsync(appId, targetId, project, contract, cancellationToken);
            foreach (var service in contract.Compose.Services)
                service.Image = running?.ComposeImages?.GetValueOrDefault(service.Name) is { Length: > 0 } image
                    ? image
                    : throw new InvalidOperationException($"the image that service '{service.Name}' runs is not known. Deploy the app to move it.");
        }
        catch (Exception ex) when (!move && ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read the images that {AppId}/{TargetId} runs; it starts again with the images of its Compose file.", appId, targetId);
        }
        return contract;
    }

    // Shorter values are shown as they are. Short values (a setting such as "20" or "7") are not credentials and would turn every digit of a log line into [REDACTED].
    private const int LogRedactionMinimumLength = 8;

    /// <summary>Reads the last lines of the running app container's output; null when it has no container.</summary>
    public async Task<string?> ReadLogsAsync(Guid appId, Guid deploymentTargetId, int lines, CancellationToken cancellationToken)
    {
        var metadata = await ReadExistingMetadataAsync(metadataStore.GetPath(appId, deploymentTargetId), cancellationToken);
        var id = metadata?.ContainerId;
        if (string.IsNullOrWhiteSpace(id)) return null;
        // The app's own secrets never leave the machine in log text, as on a failed start.
        var secrets = secretSource is null ? null : await secretSource.GetAsync(appId, deploymentTargetId, cancellationToken);
        var text = RedactValues(await GetLogsAsync(appId, deploymentTargetId, id, cancellationToken), secrets?.Values, LogRedactionMinimumLength);
        var all = text.Split('\n');
        return string.Join('\n', all.Length <= lines ? all : all[^lines..]).TrimEnd();
    }

    /// <summary>
    /// Stops the app's containers and records the runtime as paused. The deployed files and storage stay, and a
    /// paused runtime is not started again when the Runner restarts.
    /// </summary>
    public Task<bool> PauseAsync(Guid appId, Guid deploymentTargetId, CancellationToken cancellationToken)
        => turns.RunAsync(appId, deploymentTargetId, token => PauseCoreAsync(appId, deploymentTargetId, token), cancellationToken);

    private async Task<bool> PauseCoreAsync(Guid appId, Guid deploymentTargetId, CancellationToken cancellationToken)
    {
        var metadata = await ReadExistingMetadataAsync(metadataStore.GetPath(appId, deploymentTargetId), cancellationToken);
        if (metadata is null || metadata.State == RuntimeReadinessState.Paused
            || !RunnerRuntimeMetadataPolicy.IsOciContainer(metadata) || !workspace.RuntimeArtifactExists(metadata.ArtifactRoot))
            return false;
        var contract = await ContractWithRunningImagesAsync(appId, deploymentTargetId, metadata, move: false, cancellationToken);
        await RemoveContainersAsync(appId, deploymentTargetId);
        var paused = metadataStore.Clone(metadata);
        paused.ComposeJson = RunnerRuntimeMetadataPolicy.SerializeCompose(contract.Compose);
        paused.Candidate = null;
        paused.State = RuntimeReadinessState.Paused;
        paused.ContainerId = null;
        paused.ContainerName = null;
        paused.ComposeProjectId = null;
        paused.ComposeCandidateId = null;
        paused.EffectivePort = null;
        paused.EffectiveHost = null;
        await metadataStore.WriteAsync(paused, CancellationToken.None);
        return true;
    }

    /// <summary>Starts a paused runtime from the files it was deployed with, through the normal start and readiness path.</summary>
    public Task<bool> ResumeAsync(Guid appId, Guid deploymentTargetId, CancellationToken cancellationToken)
        => turns.RunAsync(appId, deploymentTargetId, token => ResumeCoreAsync(appId, deploymentTargetId, token), cancellationToken);

    private async Task<bool> ResumeCoreAsync(Guid appId, Guid deploymentTargetId, CancellationToken cancellationToken)
    {
        var metadata = await ReadExistingMetadataAsync(metadataStore.GetPath(appId, deploymentTargetId), cancellationToken);
        // Already running (a repeated resume, or one whose answer was lost) is success: the app is up.
        if (metadata is { State: RuntimeReadinessState.Ready } && !string.IsNullOrWhiteSpace(metadata.ContainerId)) return true;
        if (HasNoContainerRuntime(metadata)) return true;
        if (metadata is not { State: RuntimeReadinessState.Paused } || !workspace.RuntimeArtifactExists(metadata.ArtifactRoot))
            return false;
        // A fresh candidate identity, like a restart: brokered hosts name (and reuse) containers by it.
        var candidateId = Guid.NewGuid();
        var artifact = workspace.GetAppRuntimeCandidateApplicationDirectory(appId, deploymentTargetId, candidateId);
        try
        {
            RunnerWorkspaceService.CopyRuntimeArtifact(metadata.ArtifactRoot!, artifact);
            await ApplyCoreAsync(appId, deploymentTargetId, RunnerRuntimeMetadataPolicy.CreateApplicationContract(metadata),
                cancellationToken, artifact, candidateId);
        }
        catch
        {
            var warnings = new List<string>();
            RunnerWorkspaceService.TryDeletePreviousRuntimeArtifact(
                workspace.GetAppRuntimeCandidateDirectory(appId, deploymentTargetId, candidateId), warnings);
            throw;
        }
        return true;
    }

    /// <summary>
    /// A static site or an action-only app has no container: Pause has nothing to stop (it returns false and the
    /// app's paused state lives on the API), so Resume and Restart have nothing to start and are not a failure.
    /// </summary>
    private static bool HasNoContainerRuntime(RunnerRuntimeDeploymentMetadata? metadata)
        => metadata is null
            || metadata.State != RuntimeReadinessState.Paused && string.IsNullOrWhiteSpace(metadata.ContainerId)
                && string.IsNullOrWhiteSpace(metadata.Runtime?.Image) && string.IsNullOrWhiteSpace(metadata.ComposeJson);

    private async Task<RunnerRuntimeDeploymentMetadata?> ReadExistingMetadataAsync(
        string metadataPath,
        CancellationToken cancellationToken)
        => File.Exists(metadataPath) ? await metadataStore.ReadAsync(metadataPath, cancellationToken) : null;

    private async Task<RuntimeApplyResult> StopConfiguredRuntimeAsync(
        Guid appId,
        Guid targetId,
        ApplicationContract contract,
        CancellationToken cancellationToken)
    {
        await RemoveContainersAsync(appId, targetId);
        await metadataStore.WriteAsync(CreateStoppedMetadata(appId, targetId, contract), cancellationToken);
        return new RuntimeApplyResult();
    }

    private static RunnerRuntimeDeploymentMetadata CreateStoppedMetadata(
        Guid appId,
        Guid targetId,
        ApplicationContract contract)
        => new()
        {
            AppId = appId.ToString(),
            DeploymentTargetId = targetId.ToString(),
            Runtime = contract.Runtime,
            Health = contract.Health,
            Storage = contract.Storage,
            ComposeJson = RunnerRuntimeMetadataPolicy.SerializeCompose(contract.Compose),
            State = RuntimeReadinessState.Stopped
        };

    private async Task<RuntimeApplyAttempt> PrepareRuntimeCandidateAsync(
        Guid appId,
        Guid targetId,
        ApplicationContract contract,
        RunnerRuntimeDeploymentMetadata? previous,
        string metadataPath,
        string? artifactRoot,
        Guid? candidateId,
        Guid? deploymentAttemptId,
        CancellationToken cancellationToken)
    {
        var runtimeImage = RunnerRuntimeMetadataPolicy.RuntimeImage(contract);
        var scopedRuntime = containers as IScopedApplicationContainerRuntime;
        var effectivePort = scopedRuntime is null
            ? networkPolicy.ReservePort(appId, targetId, previous?.EffectivePort, contract.Runtime.Port) : 0;
        var resolvedCandidateId = candidateId ?? Guid.NewGuid();
        var artifact = artifactRoot ?? workspace.GetAppRuntimeCandidateApplicationDirectory(appId, targetId, resolvedCandidateId);
        artifact = workspace.ValidateRuntimeArtifactRoot(appId, targetId, artifact);
        workspace.CreateRuntimeArtifactRoot(artifact);
        var storage = workspace.PrepareApplicationStorage(appId, contract.Storage);
        var candidate = CreateCandidateMetadata(appId, targetId, contract, artifact, resolvedCandidateId, deploymentAttemptId, runtimeImage, effectivePort);
        var pending = CreatePendingMetadata(appId, targetId, contract, previous, candidate);
        await metadataStore.WriteAsync(pending, cancellationToken);
        return new RuntimeApplyAttempt(
            appId, targetId, contract, metadataPath, artifact, storage, runtimeImage, effectivePort,
            resolvedCandidateId, deploymentAttemptId, scopedRuntime, candidate, pending, previous);
    }

    private RunnerRuntimeDeploymentMetadata CreateCandidateMetadata(
        Guid appId,
        Guid targetId,
        ApplicationContract contract,
        string artifact,
        Guid candidateId,
        Guid? deploymentAttemptId,
        string runtimeImage,
        int effectivePort)
        => new()
        {
            AppId = appId.ToString(),
            DeploymentTargetId = targetId.ToString(),
            Runtime = contract.Runtime,
            Health = contract.Health,
            Storage = contract.Storage,
            ComposeJson = RunnerRuntimeMetadataPolicy.SerializeCompose(contract.Compose),
            ComposeProjectId = contract.Compose is null ? null : candidateId.ToString("N"),
            ComposeCandidateId = contract.Compose is null ? null : candidateId,
            DeploymentAttemptId = deploymentAttemptId,
            ArtifactRoot = artifact,
            ArtifactId = workspace.GetRuntimeArtifactId(artifact),
            CandidateId = candidateId,
            ContainerName = $"automaton-app-{appId:N}-{targetId:N}-{Guid.NewGuid():N}",
            RequestedRuntimeImage = runtimeImage,
            EffectivePort = effectivePort,
            State = RuntimeReadinessState.Starting
        };

    private RunnerRuntimeDeploymentMetadata CreatePendingMetadata(
        Guid appId,
        Guid targetId,
        ApplicationContract contract,
        RunnerRuntimeDeploymentMetadata? previous,
        RunnerRuntimeDeploymentMetadata candidate)
    {
        var pending = previous is null
            ? new RunnerRuntimeDeploymentMetadata
            {
                AppId = appId.ToString(),
                DeploymentTargetId = targetId.ToString(),
                Runtime = contract.Runtime,
                Health = contract.Health,
                Storage = contract.Storage,
                ComposeJson = RunnerRuntimeMetadataPolicy.SerializeCompose(contract.Compose),
                State = RuntimeReadinessState.Starting
            }
            : metadataStore.Clone(previous);
        pending.Candidate = candidate;
        pending.State = RuntimeReadinessState.Starting;
        return pending;
    }

    private async Task<RuntimeApplyResult> StartAndPromoteCandidateAsync(
        RuntimeApplyAttempt attempt,
        RunnerRuntimeDeploymentMetadata? previous,
        CancellationToken cancellationToken)
    {
        DockerApplicationContainer? started = null;
        var previousStopped = ReplacesComposeWithData(attempt, previous);
        try
        {
            started = await CreateCandidateContainerAsync(attempt, cancellationToken);
            // A previous container that is already gone (lost in a reboot) counts as stopped: nothing to stop or restart.
            if (StopsPreviousFirst(attempt, previous)
                && (await attempt.ScopedRuntime!.InspectAsync(new(attempt.AppId, attempt.TargetId), previous!.ContainerId!, cancellationToken)).Exists)
            {
                // The old container holds a lock on the data folder, so it stops before the new one starts.
                // Flag it first: a stop that fails halfway must still be undone.
                previousStopped = true;
                await attempt.ScopedRuntime!.StopAsync(new(attempt.AppId, attempt.TargetId), previous.ContainerId!, cancellationToken);
            }
            await StartCandidateRuntimeAsync(attempt, started, cancellationToken);
            await networkPolicy.WaitForReadinessAsync(attempt.EffectivePort, attempt.Contract.Health, cancellationToken,
                token => IsRunningAsync(attempt.AppId, attempt.TargetId, started.Id, token), attempt.EffectiveHost);
            if (!await IsRunningAsync(attempt.AppId, attempt.TargetId, started.Id, cancellationToken))
                throw new InvalidOperationException("The runtime container exited after readiness and before promotion.");
            var warning = await PromoteAsync(attempt.AppId, attempt.TargetId, previous, attempt.Candidate, cancellationToken);
            if (!RunnerRuntimeMetadataPolicy.HasComposeContract(attempt.Contract))
                await EnableAutoRestartAsync(attempt.AppId, attempt.TargetId, started.Id);
            if (previousStopped && RunnerRuntimeMetadataPolicy.HasComposeContract(attempt.Contract))
                warning = $"The app was away for a moment: it keeps data in volumes, so the old version stopped before the new one started. {warning}".TrimEnd();
            return new RuntimeApplyResult { PromotionIrreversible = true, Warning = warning };
        }
        catch (Exception deploymentError)
        {
            var output = await RestoreFailedCandidateAsync(attempt, previous, started, deploymentError, previousStopped);
            if (output.Length > 0)
            {
                var message = $"{deploymentError.Message} Last output of the app:{Environment.NewLine}{output}";
                if (deploymentError is TimeoutException) throw new TimeoutException(message, deploymentError);
                if (deploymentError is InvalidOperationException) throw new InvalidOperationException(message, deploymentError);
            }
            throw;
        }
    }

    private static bool ReplacesComposeWithData(RuntimeApplyAttempt attempt, RunnerRuntimeDeploymentMetadata? previous)
        => previous is { ComposeCandidateId: not null } && !string.IsNullOrWhiteSpace(previous.ContainerId)
            && RunnerRuntimeMetadataPolicy.KeepsData(attempt.Contract.Compose);

    private static bool StopsPreviousFirst(RuntimeApplyAttempt attempt, RunnerRuntimeDeploymentMetadata? previous)
        => attempt.Contract.Runtime.Update == RuntimeUpdateModes.StopFirst
            && attempt.ScopedRuntime is not null
            && !RunnerRuntimeMetadataPolicy.HasComposeContract(attempt.Contract)
            && previous is { ComposeCandidateId: null } && !string.IsNullOrWhiteSpace(previous.ContainerId);

    /// <summary>Starts the stopped previous version again after a failed stop-first update; returns a note when it cannot.</summary>
    private async Task<string> RestartStoppedPreviousAsync(RuntimeApplyAttempt attempt, RunnerRuntimeDeploymentMetadata previous)
    {
        try
        {
            if (previous.ComposeCandidateId is Guid project)
            {
                var restarted = await containers.StartComposeProjectAsync(attempt.AppId, attempt.TargetId, project,
                    RunnerRuntimeMetadataPolicy.CreateApplicationContract(previous), CancellationToken.None);
                (previous.EffectivePort, previous.EffectiveHost) = (restarted.HostPort, NetworkHost(restarted.HostAddress));
                Register(attempt.AppId, attempt.TargetId, previous.ContainerId!, previous.ContainerName, restarted.HostPort, project, previous.EffectiveHost);
                return string.Empty;
            }
            var endpoint = await attempt.ScopedRuntime!.StartApplicationAsync(
                new(attempt.AppId, attempt.TargetId), previous.ContainerId!, CancellationToken.None);
            // Docker assigns a new host port when a container starts again.
            previous.EffectivePort = endpoint.HostPort;
            previous.EffectiveHost = NetworkHost(endpoint.HostAddress);
            Register(attempt.AppId, attempt.TargetId, previous.ContainerId!, previous.ContainerName, endpoint.HostPort, host: previous.EffectiveHost);
            return string.Empty;
        }
        catch (Exception restartError)
        {
            logger.LogWarning(restartError, "Could not start the previous version of {AppId}/{TargetId} again after a failed update.",
                attempt.AppId, attempt.TargetId);
            return $"The previous version could not be started again: {restartError.Message}";
        }
    }

    private async Task<DockerApplicationContainer> CreateCandidateContainerAsync(
        RuntimeApplyAttempt attempt,
        CancellationToken cancellationToken)
    {
        if (RunnerRuntimeMetadataPolicy.HasComposeContract(attempt.Contract))
        {
            var composeCandidate = await containers.CreateComposeProjectAsync(
                attempt.AppId, attempt.TargetId, attempt.CandidateId, attempt.Contract,
                attempt.DeploymentAttemptId, cancellationToken);
            attempt.Candidate.ContainerId = composeCandidate.Id;
            attempt.Candidate.ContainerName = composeCandidate.Name;
            attempt.Candidate.ResolvedRuntimeImage = composeCandidate.Image.ResolvedReference;
            attempt.Candidate.EffectivePort = composeCandidate.HostPort;
            attempt.Candidate.EffectiveHost = attempt.EffectiveHost = NetworkHost(composeCandidate.HostAddress);
            await metadataStore.WriteAsync(attempt.Pending, cancellationToken);
            return composeCandidate;
        }
        if (containers is not IStagedApplicationContainerRuntime stagedContainers)
            throw new InvalidOperationException("Managed application lifecycle requires the staged Docker container boundary.");
        var command = attempt.Contract.Runtime.Command!;
        // Loaded at every start, including restarts after a Runner or host restart. A failure stops this
        // start and leaves it to the reconcile retry: a runtime never starts without its secrets.
        var secrets = secretSource is null ? null
            : await secretSource.GetAsync(attempt.AppId, attempt.TargetId, cancellationToken);
        var started = await stagedContainers.CreateApplicationAsync(
            new DockerApplicationContainerRequest(
                attempt.Candidate.ContainerName!, attempt.RuntimeImage, attempt.Artifact,
                command.WorkingDirectory, command, attempt.Contract.Runtime.Port, attempt.EffectivePort,
                attempt.Storage.DataDirectory, attempt.Storage.Mounts, attempt.AppId, attempt.TargetId,
                attempt.CandidateId, attempt.Contract.Storage, attempt.Contract.Runtime.User, secrets),
            cancellationToken);
        attempt.Candidate.ContainerId = started.Id;
        attempt.Candidate.ContainerName = started.Name;
        attempt.Candidate.RequestedRuntimeImage = started.Image.RequestedReference;
        attempt.Candidate.ResolvedRuntimeImage = started.Image.ResolvedReference;
        await metadataStore.WriteAsync(attempt.Pending, cancellationToken);
        return started;
    }

    private async Task StartCandidateRuntimeAsync(
        RuntimeApplyAttempt attempt,
        DockerApplicationContainer started,
        CancellationToken cancellationToken)
    {
        if (RunnerRuntimeMetadataPolicy.HasComposeContract(attempt.Contract))
        {
            attempt.EffectivePort = started.HostPort
                ?? throw new InvalidOperationException("The Compose public service did not return a routed endpoint.");
            attempt.Candidate.EffectivePort = attempt.EffectivePort;
            await metadataStore.WriteAsync(attempt.Pending, cancellationToken);
            return;
        }
        if (attempt.ScopedRuntime is null)
        {
            var stagedContainers = (IStagedApplicationContainerRuntime)containers;
            await stagedContainers.StartApplicationAsync(started.Id, cancellationToken);
        }
        else
        {
            var endpoint = await attempt.ScopedRuntime.StartApplicationAsync(
                new(attempt.AppId, attempt.TargetId), started.Id, cancellationToken);
            attempt.Candidate.EffectivePort = endpoint.HostPort;
            attempt.Candidate.EffectiveHost = NetworkHost(endpoint.HostAddress);
            attempt.EffectivePort = endpoint.HostPort;
            attempt.EffectiveHost = attempt.Candidate.EffectiveHost;
            await metadataStore.WriteAsync(attempt.Pending, cancellationToken);
        }
    }

    private async Task<string> RestoreFailedCandidateAsync(
        RuntimeApplyAttempt attempt,
        RunnerRuntimeDeploymentMetadata? previous,
        DockerApplicationContainer? started,
        Exception deploymentError,
        bool previousStopped = false)
    {
        var output = await LogFailedCandidateAsync(attempt, started);
        var cleanupWarnings = new List<string>();
        var cleaned = attempt.Candidate.ComposeCandidateId is Guid composeCandidateId
            ? await TryRemoveComposeProjectAsync(composeCandidateId, attempt.AppId, attempt.TargetId,
                cleanupWarnings, "failed runtime candidate")
            : await TryStopOwnedContainerAsync(
                started?.Id ?? attempt.Candidate.ContainerName!, attempt.AppId, attempt.TargetId,
                cleanupWarnings, "failed runtime candidate");
        foreach (var warning in cleanupWarnings) logger.LogWarning("{Warning}", warning);
        if (previousStopped)
        {
            // After the candidate is gone, so a candidate that is still running cannot hold the lock.
            var note = cleaned || previous!.ComposeCandidateId is null
                ? await RestartStoppedPreviousAsync(attempt, previous!)
                : "The previous version was not started again: the failed one could not be removed, and both would write to the same data. Restart the Runner to try again.";
            if (note.Length > 0)
            {
                logger.LogWarning("{AppId}/{TargetId}: {Note}", attempt.AppId, attempt.TargetId, note);
                registry.MarkFailed(attempt.AppId, attempt.TargetId, note);
                output = output.Length > 0 ? $"{output}{Environment.NewLine}{note}" : note;
            }
        }
        try
        {
            await RestoreMetadataAfterFailureAsync(attempt, previous, cleaned, deploymentError);
        }
        catch (Exception restoreError)
        {
            logger.LogWarning(restoreError,
                "Could not restore managed runtime metadata after deployment failure for {AppId}/{TargetId}.",
                attempt.AppId, attempt.TargetId);
        }
        return output;
    }

    internal static readonly TimeSpan LogCollectionTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Logs the failed container's output and returns its last lines for the deploy error.</summary>
    private async Task<string> LogFailedCandidateAsync(RuntimeApplyAttempt attempt, DockerApplicationContainer? started)
    {
        if (started is null) return string.Empty;
        try
        {
            // Bounded: a Runner that cannot reach Docker must still answer with the error it has.
            using var logLimit = new CancellationTokenSource(LogCollectionTimeout);
            var logs = await GetLogsAsync(attempt.AppId, attempt.TargetId, started.Id, logLimit.Token);
            logger.LogWarning("Managed application container {ContainerId} failed before promotion. Logs: {Logs}", started.Id, logs);
            var secrets = secretSource is null ? null
                : await secretSource.GetAsync(attempt.AppId, attempt.TargetId, CancellationToken.None);
            return LastLines(RedactValues(logs, secrets?.Values), 20, 2000);
        }
        catch (Exception cleanupError)
        {
            logger.LogWarning(cleanupError, "Could not collect logs for failed managed runtime container {ContainerId}.", started.Id);
            return string.Empty;
        }
    }

    internal static string RedactValues(string logs, IEnumerable<string>? secrets, int minimumLength = 1)
    {
        foreach (var secret in secrets ?? [])
            if (secret.Length >= minimumLength) logs = logs.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
        return logs;
    }

    internal static string LastLines(string? logs, int maxLines, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(logs)) return string.Empty;
        var tail = string.Join(Environment.NewLine,
            logs.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0).TakeLast(maxLines));
        return tail.Length > maxChars ? tail[^maxChars..] : tail;
    }

    private async Task RestoreMetadataAfterFailureAsync(
        RuntimeApplyAttempt attempt,
        RunnerRuntimeDeploymentMetadata? previous,
        bool candidateCleanupConfirmed,
        Exception deploymentError)
    {
        if (candidateCleanupConfirmed && previous is not null)
        {
            await metadataStore.WriteAsync(previous, CancellationToken.None);
            return;
        }
        if (candidateCleanupConfirmed && File.Exists(attempt.MetadataPath))
        {
            File.Delete(attempt.MetadataPath);
            return;
        }

        attempt.Candidate.State = RuntimeReadinessState.Failed;
        attempt.Candidate.LastError = deploymentError.Message;
        var retained = previous is null ? metadataStore.Clone(attempt.Pending) : metadataStore.Clone(previous);
        retained.Candidate = attempt.Candidate;
        retained.State = previous?.State ?? RuntimeReadinessState.Failed;
        await metadataStore.WriteAsync(retained, CancellationToken.None);
    }

    public Task StopAsync(Guid appId, Guid deploymentTargetId)
        => turns.InterruptAndRunAsync(appId, deploymentTargetId, async () =>
        {
            await RemoveContainersAsync(appId, deploymentTargetId);
            lock (gate) return pendingReconciliation.Remove(metadataStore.GetPath(appId, deploymentTargetId));
        });

    private async Task RemoveContainersAsync(Guid appId, Guid deploymentTargetId)
    {
        var key = new DeploymentRuntimeKey(appId, deploymentTargetId);
        ActiveContainer? current;
        lock (gate)
        {
            active.Remove(key, out current);
        }
        registry.Remove(appId, deploymentTargetId);
        var metadataPath = metadataStore.GetPath(appId, deploymentTargetId);
        var metadata = File.Exists(metadataPath)
            ? await metadataStore.ReadAsync(metadataPath, CancellationToken.None)
            : null;
        var warnings = new List<string>();
        await TryRemoveComposeProjectAsync(current?.ComposeCandidateId ?? metadata?.ComposeCandidateId,
            appId, deploymentTargetId, warnings, "explicit runtime stop");
        await TryRemoveComposeProjectAsync(metadata?.Candidate?.ComposeCandidateId,
            appId, deploymentTargetId, warnings, "pending runtime candidate");
        var ids = GetCleanupContainerReferences(current?.ContainerId, metadata);
        if (containers is IApplicationContainerCleanupRuntime cleanup)
            await cleanup.RemoveTargetContainersAsync(new(appId, deploymentTargetId));
        foreach (var id in ids)
            await TryStopOwnedContainerAsync(id, appId, deploymentTargetId, warnings, "explicit runtime stop");
        foreach (var warning in warnings)
            logger.LogWarning("{Warning}", warning);
        if (warnings.Count > 0)
            throw new InvalidOperationException($"Managed runtime cleanup for {appId}/{deploymentTargetId} is incomplete; target state was preserved for retry. {string.Join(" ", warnings)}");
        networkPolicy.ReleasePorts(appId, deploymentTargetId);
    }

    private static HashSet<string> GetCleanupContainerReferences(
        string? currentId, RunnerRuntimeDeploymentMetadata? metadata)
        => new[] { currentId, metadata?.ContainerId, metadata?.Candidate?.ContainerId,
            metadata?.Candidate?.ContainerName }.Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!).ToHashSet(StringComparer.Ordinal);

    private async Task<string?> PromoteAsync(
        Guid appId,
        Guid targetId,
        RunnerRuntimeDeploymentMetadata? previous,
        RunnerRuntimeDeploymentMetadata candidate,
        CancellationToken cancellationToken)
    {
        var readyCandidate = metadataStore.Clone(candidate);
        readyCandidate.State = RuntimeReadinessState.Ready;
        readyCandidate.Candidate = null;
        await WritePromotionCheckpointAsync(appId, targetId, previous, readyCandidate, cancellationToken);
        var old = PromoteInMemory(appId, targetId, previous, readyCandidate);
        AppServes(appId);
        if (routeSwitch?.Invoke() is { } gateway) await gateway.WaitUntilSwitchedAsync(CancellationToken.None);
        var warnings = await RemovePreviousRuntimeAsync(appId, targetId, old, previous, candidate);
        await CompactReadyMetadataAsync(readyCandidate, warnings);
        return warnings.Count == 0 ? null : string.Join(" ", warnings);
    }

    private async Task WritePromotionCheckpointAsync(
        Guid appId,
        Guid targetId,
        RunnerRuntimeDeploymentMetadata? previous,
        RunnerRuntimeDeploymentMetadata readyCandidate,
        CancellationToken cancellationToken)
    {
        // This durable candidate record is the recovery point immediately before
        // the irreversible registry/color transition.
        var checkpoint = previous is null
            ? CreateStartingMetadata(appId, targetId, readyCandidate)
            : metadataStore.Clone(previous);
        checkpoint.Candidate = readyCandidate;
        checkpoint.State = RuntimeReadinessState.Starting;
        await metadataStore.WriteAsync(checkpoint, cancellationToken);
    }

    private static RunnerRuntimeDeploymentMetadata CreateStartingMetadata(
        Guid appId,
        Guid targetId,
        RunnerRuntimeDeploymentMetadata readyCandidate)
        => new()
        {
            AppId = appId.ToString(),
            DeploymentTargetId = targetId.ToString(),
            Runtime = readyCandidate.Runtime,
            Health = readyCandidate.Health,
            Storage = readyCandidate.Storage,
            ComposeJson = readyCandidate.ComposeJson,
            ComposeProjectId = readyCandidate.ComposeProjectId,
            ComposeCandidateId = readyCandidate.ComposeCandidateId,
            State = RuntimeReadinessState.Starting
        };

    private ActiveContainer? PromoteInMemory(
        Guid appId,
        Guid targetId,
        RunnerRuntimeDeploymentMetadata? previous,
        RunnerRuntimeDeploymentMetadata readyCandidate)
    {
        var key = new DeploymentRuntimeKey(appId, targetId);
        lock (gate)
        {
            active.TryGetValue(key, out var old);
            old ??= CreatePreviousRuntime(appId, targetId, previous);
            active[key] = new ActiveContainer(
                appId, targetId, readyCandidate.ContainerId!, readyCandidate.ContainerName!, readyCandidate.EffectivePort!.Value,
                readyCandidate.ComposeCandidateId);
            registry.Register(appId, targetId, readyCandidate.EffectivePort.Value, readyCandidate.EffectiveHost);
            return old;
        }
    }

    private static ActiveContainer? CreatePreviousRuntime(
        Guid appId,
        Guid targetId,
        RunnerRuntimeDeploymentMetadata? previous)
        => string.IsNullOrWhiteSpace(previous?.ContainerId)
            ? null
            : new ActiveContainer(
                appId,
                targetId,
                previous.ContainerId!,
                previous.ContainerName ?? previous.ContainerId!,
                previous.EffectivePort ?? 0,
                previous.ComposeCandidateId);

    private async Task<List<string>> RemovePreviousRuntimeAsync(
        Guid appId,
        Guid targetId,
        ActiveContainer? old,
        RunnerRuntimeDeploymentMetadata? previous,
        RunnerRuntimeDeploymentMetadata candidate)
    {
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(old?.ContainerId)) return warnings;
        var oldRemoved = previous?.ComposeCandidateId is Guid composeCandidateId
            ? await TryRemoveComposeProjectAsync(composeCandidateId, appId, targetId, warnings, "previous runtime")
            : await TryStopOwnedContainerAsync(old.ContainerId, appId, targetId, warnings, "previous runtime");
        if (oldRemoved && previous?.ArtifactRoot is not null
            && !string.Equals(previous.ArtifactRoot, candidate.ArtifactRoot, StringComparison.OrdinalIgnoreCase))
            RunnerWorkspaceService.TryDeletePreviousRuntimeArtifact(previous.ArtifactRoot, warnings);
        return warnings;
    }

    private async Task CompactReadyMetadataAsync(
        RunnerRuntimeDeploymentMetadata readyCandidate,
        ICollection<string> warnings)
    {
        try { await metadataStore.WriteAsync(readyCandidate, CancellationToken.None); }
        catch (Exception ex)
        {
            warnings.Add($"Runtime metadata compaction deferred until Runner reconciliation: {ex.Message}");
        }
    }

    private async Task<bool> TryStopOwnedContainerAsync(
        string containerIdOrName,
        Guid appId,
        Guid targetId,
        ICollection<string> warnings,
        string description)
    {
        DockerContainerIdentity identity;
        try
        {
            identity = await InspectAsync(appId, targetId, containerIdOrName, CancellationToken.None);
        }
        catch (Exception ex)
        {
            warnings.Add($"{description} cleanup deferred because ownership could not be verified for {containerIdOrName}: {ex.Message}");
            return false;
        }
        if (!identity.Exists)
            return true;
        if (!RunnerRuntimeMetadataPolicy.HasExpectedIdentity(identity, appId, targetId))
        {
            warnings.Add($"Preserved {description} container {containerIdOrName}; Automaton ownership labels did not match.");
            return false;
        }
        try
        {
            await StopAndRemoveAsync(appId, targetId, identity.Id, CancellationToken.None);
            return true;
        }
        catch (Exception ex)
        {
            warnings.Add($"{description} cleanup deferred: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> TryRemoveComposeProjectAsync(
        Guid? candidateId,
        Guid appId,
        Guid targetId,
        ICollection<string> warnings,
        string description)
    {
        if (candidateId is null) return true;
        try
        {
            await containers.RemoveComposeProjectAsync(new(appId, targetId), candidateId.Value, CancellationToken.None);
            return true;
        }
        catch (Exception ex)
        {
            warnings.Add($"{description} cleanup deferred: {ex.Message}");
            return false;
        }
    }

    private async Task RetryPendingReconciliationUntilCompleteAsync(CancellationToken cancellationToken)
    {
        // Retries on the stepped schedule (2s, 5s, 15s, 30s, 1m, 2m, then every 5m) until every pending
        // runtime is reconciled or the Runner stops, so a persistent failure does not hammer the server.
        var pipeline = new ResiliencePipelineBuilder<bool>()
            .AddRetry(new RetryStrategyOptions<bool>
            {
                MaxRetryAttempts = int.MaxValue,
                ShouldHandle = args => ValueTask.FromResult(args.Outcome.Result is false),
                DelayGenerator = args => ValueTask.FromResult<TimeSpan?>(
                    RetrySchedule.Delay(args.AttemptNumber, RetrySchedule.BackgroundCeiling, Random.Shared.NextDouble())),
                OnRetry = args =>
                {
                    logger.LogInformation("Managed application reconciliation is still pending; retrying in {RetryDelay}.",
                        args.RetryDelay);
                    return default;
                }
            })
            .Build();
        try
        {
            await pipeline.ExecuteAsync(async token =>
            {
                await RetryPendingReconciliationAsync(token);
                lock (gate) return pendingReconciliation.Count == 0;
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private readonly SemaphoreSlim retrying = new(1, 1);
    private bool retryQueued;

    internal async Task RetryPendingReconciliationAsync(CancellationToken cancellationToken)
    {
        await retrying.WaitAsync(cancellationToken);
        try { await RetryPendingAsync(cancellationToken); }
        finally { retrying.Release(); }
    }

    private void RetryNow()
    {
        lock (gate)
        {
            if (!acceptingLifecycleWork || retryQueued || pendingReconciliation.Count == 0) return;
            retryQueued = true;
            reconciliationTask = Task.WhenAll(reconciliationTask ?? Task.CompletedTask, RetryOnceAsync());
        }

        async Task RetryOnceAsync()
        {
            await Task.Yield();
            try
            {
                await retrying.WaitAsync(reconciliationCts.Token);
                lock (gate) retryQueued = false;
                try { await RetryPendingAsync(reconciliationCts.Token); }
                finally { retrying.Release(); }
            }
            catch (OperationCanceledException) { }
        }
    }

    private async Task RetryPendingAsync(CancellationToken cancellationToken)
    {
        string[] paths;
        lock (gate) paths = pendingReconciliation.ToArray();
        foreach (var path in paths)
        {
            try
            {
                await ReconcileMetadataAsync(path, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (InvalidOperationException ex) when (ex.Message == BrokeredApplicationContainerRuntime.IdentityRequiredMessage)
            {
                logger.LogInformation("Waiting for the Runner to connect to the server before recovering {MetadataPath}.", path);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not retry managed application container reconciliation from {MetadataPath}", path);
            }
        }
    }

    private void Register(Guid appId, Guid targetId, string id, string? name, int? port, Guid? composeCandidateId = null, string? host = null)
    {
        if (port is not > 0) return;
        lock (gate) active[new DeploymentRuntimeKey(appId, targetId)] = new ActiveContainer(appId, targetId, id, name ?? id, port.Value, composeCandidateId);
        registry.Register(appId, targetId, port.Value, host);
        AppServes(appId);
    }

    private static string? NetworkHost(string? hostAddress)
        => hostAddress is not null && !System.Net.IPAddress.TryParse(hostAddress, out _) ? hostAddress : null;

    private Task<DockerContainerIdentity> InspectAsync(Guid appId, Guid targetId, string id, CancellationToken cancellationToken)
        => containers is IScopedApplicationContainerRuntime scoped
            ? scoped.InspectAsync(new(appId, targetId), id, cancellationToken)
            : containers.InspectAsync(id, cancellationToken);

    private Task<bool> IsRunningAsync(Guid appId, Guid targetId, string id, CancellationToken cancellationToken)
        => containers is IScopedApplicationContainerRuntime scoped
            ? scoped.IsRunningAsync(new(appId, targetId), id, cancellationToken)
            : containers.IsRunningAsync(id, cancellationToken);

    private Task<string> GetLogsAsync(Guid appId, Guid targetId, string id, CancellationToken cancellationToken)
        => containers is IScopedApplicationContainerRuntime scoped
            ? scoped.GetLogsAsync(new(appId, targetId), id, cancellationToken)
            : containers.GetLogsAsync(id, cancellationToken);

    private Task StopAndRemoveAsync(Guid appId, Guid targetId, string id, CancellationToken cancellationToken)
        => containers is IScopedApplicationContainerRuntime scoped
            ? scoped.StopAndRemoveAsync(new(appId, targetId), id, cancellationToken)
            : containers.StopAndRemoveAsync(id, cancellationToken);

    private sealed record ActiveContainer(
        Guid AppId, Guid TargetId, string ContainerId, string ContainerName, int Port, Guid? ComposeCandidateId = null);
}
