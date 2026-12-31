using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services;

/// <summary>
/// Coordinates removal of an app runtime with its assigned Runner and records cleanup state.
/// </summary>
public sealed class AppDeploymentTargetRuntimeCleanupService(
    ApplicationDbContext dbContext,
    IRunnerActionCommands gateway)
{
    internal const string MayStillFinishText = "The Runner did not finish in time. It may still be deleting; try again in a few minutes. Trying again is safe.";
    internal const string PartlyRemovedText = "The Runner did not answer in time and may be offline. Some of it may already be deleted; try again when the Runner is back online. Trying again is safe.";

    internal static string NothingRemovedText(string environment) =>
        $"The Runner did not answer in time and may be offline. Nothing was removed from the environment '{environment}'; try again when the Runner is back online.";

    private static (string Begun, string NotBegun) TimeoutTexts(AppDeploymentTarget target, bool dataStep) =>
        (target.LastCleanupError is MayStillFinishText or PartlyRemovedText ? PartlyRemovedText : MayStillFinishText,
            !dataStep && IsUntouched(target) ? NothingRemovedText(target.Name) : PartlyRemovedText);

    private static bool IsUntouched(AppDeploymentTarget target) =>
        target.LastCleanupAttemptAt is null
        || target.LastCleanupError == NothingRemovedText(target.Name)
        || !target.CleanupPending && target.LastSuccessfulDeploymentAt > target.LastCleanupAttemptAt;

    public async Task<bool> CleanupForDeletionAsync(
        AppDeploymentTarget target, bool abandonOfflineRuntime, CancellationToken cancellationToken,
        List<string>? skippedHostCleanup = null)
    {
        if (abandonOfflineRuntime && !RunnerPresenceEvaluator.IsOnline(
                target.ExecutionRunner?.ConnectionId, target.ExecutionRunner?.LastHeartbeatAtUtc, DateTime.UtcNow))
        {
            skippedHostCleanup?.Add(
                $"Environment '{target.Name}' on Runner '{target.ExecutionRunner?.Name}': containers and data may remain on that machine.");
            return false;
        }

        var cleaned = await CleanupRuntimeAsync(target, cancellationToken, abandonIfUnresponsive: abandonOfflineRuntime);
        if (!cleaned)
        {
            skippedHostCleanup?.Add(
                $"Environment '{target.Name}' on Runner '{target.ExecutionRunner?.Name}': containers and data may remain on that machine.");
        }
        return cleaned;
    }

    public async Task<bool> CleanupRuntimeAsync(
        AppDeploymentTarget target,
        CancellationToken cancellationToken,
        bool deleteApplicationStorage = false,
        bool abandonIfUnresponsive = false)
    {
        var (begunText, notBegunText) = TimeoutTexts(target, deleteApplicationStorage);
        target.CleanupPending = true;
        target.LastCleanupAttemptAt = DateTimeOffset.UtcNow;
        target.LastCleanupError = null;
        target.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);

        var runner = target.ExecutionRunner;
        if (runner is null || !runner.LastHeartbeatAtUtc.HasValue || runner.LastHeartbeatAtUtc < DateTime.UtcNow - RunnerPresenceEvaluator.OfflineThreshold)
        {
            await RecordCleanupFailureAsync(
                target,
                "The assigned Runner must be online to clean up this deployed target.",
                cancellationToken);
        }

        try
        {
            var result = await gateway.SendBoundedAsync<CleanupAppDeploymentTargetResult>(runner!.Id,
                deleteApplicationStorage ? "cleanup-app-resources" : "cleanup-target-resources",
                new CleanupAppDeploymentTargetRequest(target.WebAppId, target.Id, deleteApplicationStorage,
                    UnpublishStaticSite: target.IsDefault || deleteApplicationStorage), cancellationToken);
            if (!result.Success || result.AppId != target.WebAppId || result.DeploymentTargetId != target.Id)
            {
                await RecordCleanupFailureAsync(
                    target,
                    result.Error ?? "The Runner could not clean up this deployment target.",
                    cancellationToken);
            }
        }
        catch (AppDeploymentTargetConflictException)
        {
            throw;
        }
        catch (RunnerNotRespondingException) when (abandonIfUnresponsive)
        {
            target.CleanupPending = false;
            target.LastCleanupError = null;
            target.UpdatedAt = DateTimeOffset.UtcNow;
            await dbContext.SaveChangesAsync(CancellationToken.None);
            return false;
        }
        catch (RunnerNotRespondingException exception)
        {
            await RecordCleanupFailureAsync(
                target,
                exception.HasStarted ? begunText : notBegunText,
                CancellationToken.None);
        }
        catch (InvalidOperationException exception) when (!string.IsNullOrWhiteSpace(exception.Message))
        {
            // The Runner answered but could not perform cleanup; an outdated Runner rejects newer commands.
            await RecordCleanupFailureAsync(
                target,
                $"The Runner could not clean up this target: {exception.Message} If the Runner is outdated, upgrade it from Studio > Runners.",
                CancellationToken.None);
        }
        catch (Exception)
        {
            await RecordCleanupFailureAsync(
                target,
                "Runner cleanup request failed. Retry when the Runner is online.",
                CancellationToken.None);
        }

        target.CleanupPending = false;
        target.LastCleanupError = null;
        target.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    private async Task RecordCleanupFailureAsync(
        AppDeploymentTarget target,
        string error,
        CancellationToken cancellationToken)
    {
        target.CleanupPending = true;
        target.LastCleanupError = error.Length <= 1000 ? error : error[..1000];
        target.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        throw new AppDeploymentTargetConflictException(target.LastCleanupError);
    }
}
