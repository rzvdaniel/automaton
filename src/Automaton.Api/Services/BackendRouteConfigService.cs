using System.Collections.Concurrent;
using System.Text;
using Automaton.Api.Config;
using Automaton.Api.Data;
using Automaton.Api.Enums;
using Automaton.Core.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Automaton.Api.Services;

public class BackendRouteConfigService
{
    private const string RouteFileName = "managed-runtime-routes.yml";

    // The service is scoped, so concurrent deploys each have an instance but share one route file and one temporary
    // file. Refreshes run one at a time, and the later one reads the database after the earlier one has written.
    private static readonly SemaphoreSlim RefreshLock = new(1, 1);
    // Apps whose deploy is not saved yet, so that a refresh by another request keeps their routes (#2821).
    private static readonly ConcurrentDictionary<Guid, bool> PendingTargets = new();
    internal static readonly long RouteFilesLockKey = PostgresAdvisoryLockKey.From("automaton:route-files");

    private readonly ApplicationDbContext dbContext;
    private readonly PublishedAppsConfig publishedAppsConfig;
    private readonly IWebHostEnvironment environment;
    private readonly ILogger<BackendRouteConfigService> logger;
    private readonly RunnerGatewayRegistry? gateways;
    private readonly string frameAncestors;

    private sealed record RouteTarget(
        Guid AppId,
        Guid DeploymentTargetId,
        bool IsDefault,
        string RuntimeServiceName,
        string? Slug,
        bool RequiresAuthentication,
        IReadOnlyList<string> OpenPaths,
        IReadOnlyList<CustomDomainRoute>? CustomDomains = null,
        Guid? RunnerId = null,
        RunnerGateway? Gateway = null,
        bool IsStaticSite = false);

    // A verified domain of a public app. The primary one (if any) is the app's address; the others redirect to it.
    private sealed record CustomDomainRoute(Guid Id, string Host, bool IsPrimary);

    public BackendRouteConfigService(
        ApplicationDbContext dbContext,
        IOptions<PublishedAppsConfig> publishedAppsConfig,
        IWebHostEnvironment environment,
        ILogger<BackendRouteConfigService> logger,
        RunnerGatewayRegistry? gateways = null,
        IConfiguration? configuration = null)
    {
        frameAncestors = AppPageHeaders.FrameAncestors(configuration?.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? []);
        this.gateways = gateways;
        this.dbContext = dbContext;
        this.publishedAppsConfig = publishedAppsConfig.Value;
        this.environment = environment;
        this.logger = logger;
    }

    /// <summary>
    /// Reconciles managed runtime routes from target-local promotion state.
    /// A pending state is accepted only while a validated generic package
    /// deployment is completing its API-side finalization; it is not persisted
    /// or inferred from the mutable application contract. Every refresh keeps it until <see cref="ForgetPending"/>.
    /// </summary>
    public virtual async Task RefreshAsync(
        CancellationToken cancellationToken = default,
        Guid? pendingGenericRuntimeTargetId = null,
        bool? pendingGenericRuntimeDeployed = null)
    {
        if (pendingGenericRuntimeTargetId.HasValue != pendingGenericRuntimeDeployed.HasValue)
        {
            throw new ArgumentException(
                "A pending generic runtime target and its deployment state must be supplied together.",
                nameof(pendingGenericRuntimeTargetId));
        }

        if (pendingGenericRuntimeTargetId is { } targetId) PendingTargets[targetId] = pendingGenericRuntimeDeployed!.Value;

        await RefreshLock.WaitAsync(cancellationToken);
        try
        {
            await using var otherApi = await WaitForOtherApiAsync(cancellationToken);
            await RestoreGatewaysAsync(cancellationToken);
            var routes = await LoadSelfHostedRoutesAsync(CreateEligibleTargets(), cancellationToken);

            await WriteRoutesAsync(routes, cancellationToken);
            await SaveGatewaysAsync(cancellationToken);
        }
        finally
        {
            RefreshLock.Release();
        }
    }

    public void ForgetPending(Guid deploymentTargetId) => PendingTargets.TryRemove(deploymentTargetId, out _);

    // Two APIs can share the files during an update. The later one reads the database after the earlier one has written.
    private async Task<NpgsqlConnection?> WaitForOtherApiAsync(CancellationToken cancellationToken)
    {
        if (!dbContext.Database.IsNpgsql()) return null;
        var connection = new NpgsqlConnection(dbContext.Database.GetConnectionString());
        try
        {
            await connection.OpenAsync(cancellationToken);
            var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, transaction) { CommandTimeout = 60 };
            command.Parameters.AddWithValue("key", RouteFilesLockKey);
            await command.ExecuteNonQueryAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private string GatewayStatePath => Path.Combine(ResolveRootPath(), ".runner-gateways");

    private async Task RestoreGatewaysAsync(CancellationToken cancellationToken)
    {
        if (gateways is null) return;
        var runnerIds = (await dbContext.Runners.AsNoTracking().Select(runner => runner.Id).ToListAsync(cancellationToken)).ToHashSet();
        await gateways.RestoreAsync(GatewayStatePath, runnerIds, cancellationToken);
    }

    private async Task SaveGatewaysAsync(CancellationToken cancellationToken)
    {
        if (gateways is null) return;
        try { await gateways.SaveAsync(GatewayStatePath, cancellationToken); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not save the Runner gateways; routes use the tunnel after the next API restart until Runners report");
        }
    }

    private IQueryable<Automaton.Api.Entities.AppDeploymentTarget> CreateEligibleTargets()
    {
        var pending = PendingTargets.ToArray();
        var deployed = pending.Where(target => target.Value).Select(target => target.Key).ToList();
        var removed = pending.Where(target => !target.Value).Select(target => target.Key).ToList();
        return dbContext.AppDeploymentTargets.AsNoTracking()
            .Where(target => target.WebApp.DeletionClaimId == null)
            .Where(target => deployed.Contains(target.Id)
                || (target.GenericRuntimeDeployed && !removed.Contains(target.Id)));
    }

    private async Task<List<RouteTarget>> LoadSelfHostedRoutesAsync(
        IQueryable<Automaton.Api.Entities.AppDeploymentTarget> eligibleTargets,
        CancellationToken cancellationToken)
    {
        var candidates = await eligibleTargets
            .Where(target =>
                target.ExecutionRunnerId != null &&
                !dbContext.HostedRunners.Any(hostedRunner =>
                    hostedRunner.RunnerId == target.ExecutionRunnerId))
            .Join(
                dbContext.Runners.AsNoTracking(),
                target => target.ExecutionRunnerId,
                runner => (Guid?)runner.Id,
                (target, runner) => new
                {
                    Target = target,
                    runner.Purpose,
                    runner.ApplicationProfile
                })
            .OrderBy(candidate => candidate.Target.WebAppId)
            .ThenBy(candidate => candidate.Target.Id)
            .Select(candidate => new
            {
                candidate.Purpose,
                candidate.ApplicationProfile,
                candidate.Target.WebAppId,
                candidate.Target.Id,
                candidate.Target.IsDefault,
                candidate.Target.ExecutionRunnerId,
                candidate.Target.WebApp.IsPaused,
                RequiresAuthentication = candidate.Target.WebApp.RequiresAuthentication,
                candidate.Target.WebApp.ApplicationContractJson,
                Slug = candidate.Target.IsDefault &&
                    candidate.Target.WebApp.IsPublished &&
                    candidate.Target.WebApp.RuntimeVisibility == AppRuntimeVisibilities.Public &&
                    candidate.Target.WebApp.AccessStatus == AppAccessStatuses.Active
                    ? candidate.Target.WebApp.PublicUrl
                    : null
            })
            .ToListAsync(cancellationToken);

        var domainAppIds = candidates.Where(candidate => candidate.Slug != null).Select(candidate => candidate.WebAppId).Distinct().ToList();
        var domains = domainAppIds.Count == 0
            ? []
            : await dbContext.AppCustomDomains.AsNoTracking()
                .Where(domain => domainAppIds.Contains(domain.WebAppId) && domain.VerifiedAt != null)
                .OrderBy(domain => domain.CreatedAt)
                .Select(domain => new { domain.WebAppId, Route = new CustomDomainRoute(domain.Id, domain.Host, domain.IsPrimary && domain.LiveAt != null) })
                .ToListAsync(cancellationToken);

        return candidates
            .Where(candidate => SelfHostedRuntimeTunnelPolicy.AllowsRuntimeTunnel(
                candidate.Purpose,
                candidate.ApplicationProfile))
            .Select(candidate =>
            {
                var isStaticSite = IsStaticSite(candidate.ApplicationContractJson);
                var gateway = FindDirectGateway(candidate.ExecutionRunnerId, candidate.IsPaused, isStaticSite, candidate.IsDefault);
                return new RouteTarget(
                    candidate.WebAppId,
                    candidate.Id,
                    candidate.IsDefault,
                    gateway is null
                        ? publishedAppsConfig.RuntimeTunnelServiceName.Trim()
                        : GatewayName(candidate.ExecutionRunnerId!.Value),
                    candidate.Slug,
                    candidate.RequiresAuthentication,
                    ReadOpenPaths(candidate.ApplicationContractJson),
                    candidate.Slug is null
                        ? null
                        : domains.Where(domain => domain.WebAppId == candidate.WebAppId).Select(domain => domain.Route).ToList(),
                    candidate.ExecutionRunnerId,
                    gateway,
                    isStaticSite is true);
            })
            .ToList();
    }

    // A paused app answers with the tunnel's "paused" page, so it stays on the tunnel; so does any Runner whose gateway
    // the server could not reach, and a static site while the gateway is of a version that does not serve sites.
    private RunnerGateway? FindDirectGateway(Guid? runnerId, bool isPaused, bool? isStaticSite, bool isDefault)
    {
        if (isPaused || isStaticSite is null || runnerId is not { } id || gateways?.Find(id) is not { } gateway) return null;
        return isStaticSite is false || isDefault && gateway.ServesSites ? gateway : null;
    }

    private static bool? IsStaticSite(string contractJson)
    {
        try { return ApplicationContractSerialization.Deserialize(contractJson).IsStaticSite; }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException) { return null; }
    }

    private static string GatewayName(Guid runnerId) => $"gateway-{runnerId:N}";

    private static IReadOnlyList<string> ReadOpenPaths(string contractJson)
    {
        try
        {
            return ApplicationContractSerialization.Deserialize(contractJson).OpenPaths
                .Where(ApplicationContractValidator.IsValidOpenPath)
                .Take(ApplicationContractValidator.MaxOpenPaths)
                .ToList();
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException)
        {
            return [];
        }
    }

    private static string BuildOpenPathRule(string openPath)
        => openPath.EndsWith("/*", StringComparison.Ordinal)
            ? $"PathPrefix(`{openPath[..^1]}`)"
            : $"Path(`{openPath}`)";

    // Never let a request climb out of an open path with dot segments or encoded slashes.
    private const string OpenPathTraversalGuard = " && !PathRegexp(`([.][.]|%2[eEfF]|%5[cC])`)";

    private async Task WriteRoutesAsync(List<RouteTarget> routes, CancellationToken cancellationToken)
    {
        var rootPath = ResolveRootPath();
        Directory.CreateDirectory(rootPath);

        var targetPath = Path.Combine(rootPath, RouteFileName);
        var tempPath = Path.Combine(rootPath, $"{RouteFileName}.tmp");
        var backupPath = Path.Combine(rootPath, $"{RouteFileName}.bak");

        if (routes.Count == 0)
        {
            if (File.Exists(targetPath))
            {
                File.Copy(targetPath, backupPath, overwrite: true);
                File.Delete(targetPath);
            }

            logger.LogInformation(
                "Removed managed runtime routes because no active routes remain at {TargetPath}",
                targetPath);
            return;
        }

        await WriteConfigAtomicallyAsync(routes, targetPath, tempPath, backupPath, cancellationToken);

        logger.LogInformation(
            "Refreshed managed runtime routes for {RouteCount} target(s) at {TargetPath}",
            routes.Count,
            targetPath);
    }

    private async Task WriteConfigAtomicallyAsync(
        IReadOnlyCollection<RouteTarget> routes,
        string targetPath,
        string tempPath,
        string backupPath,
        CancellationToken cancellationToken)
    {
        var content = BuildConfig(routes);
        await File.WriteAllTextAsync(tempPath, content, new UTF8Encoding(false), cancellationToken);

        try
        {
            if (File.Exists(targetPath))
            {
                File.Copy(targetPath, backupPath, overwrite: true);
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    private string BuildConfig(IReadOnlyCollection<RouteTarget> routes)
    {
        var builder = new StringBuilder();
        builder.AppendLine("http:");

        AppendRouters(builder, routes);
        AppendMiddlewares(builder, routes);
        AppendGatewayServices(builder, routes);

        return builder.ToString();
    }

    private void AppendRouters(StringBuilder builder, IReadOnlyCollection<RouteTarget> routes)
    {
        builder.AppendLine("  routers:");
        foreach (var route in routes.Where(route => route.IsDefault))
        {
            var key = $"private-{route.AppId:N}";
            var host = PublishedAppHostNames.BuildPrivateAppHost(
                route.AppId, publishedAppsConfig.PublicBaseUrlHost);
            AppendRuntimeRouter(builder, route, key, host,
                PublishedAppHostNames.BuildPrivateTargetPath(route.AppId, route.DeploymentTargetId, true), 50, true);

            // Paths the app declares open (webhooks, callbacks) skip sign-in; they sit above the private router.
            for (var index = 0; index < route.OpenPaths.Count; index++)
            {
                AppendRuntimeRouter(builder, route, $"{key}-open{index}", host, string.Empty, 60, false,
                    BuildOpenPathRule(route.OpenPaths[index]) + OpenPathTraversalGuard, $"{key}-rewrite");
            }
        }

        foreach (var route in routes.Where(route => !route.IsDefault))
        {
            var key = $"target-{route.DeploymentTargetId:N}";
            var prefix = BuildTargetRoutePrefix(route.AppId, route.DeploymentTargetId);
            var host = PublishedAppHostNames.BuildPrivateAppHost(
                route.AppId, publishedAppsConfig.PublicBaseUrlHost);
            AppendRuntimeRouter(builder, route, key, host, prefix, 110, true);
        }

        foreach (var route in routes.Where(route => !string.IsNullOrWhiteSpace(route.Slug)))
        {
            var key = $"slug-{route.AppId:N}";
            var host = PublishedAppHostNames.BuildPublishedAppHost(
                route.Slug!, publishedAppsConfig.PublicBaseUrlHost);
            var primary = PrimaryDomain(route);
            if (primary is null)
            {
                AppendRuntimeRouter(builder, route, key, host, "/", 50, route.RequiresAuthentication);
            }
            else
            {
                AppendRedirectRouter(builder, route, key, host, primary, publishedAppsConfig.CertificateResolver);
            }

            foreach (var domain in route.CustomDomains ?? [])
            {
                var domainKey = $"domain-{domain.Id:N}";
                if (primary is null || domain.Id == primary.Id)
                {
                    // The route reuses the app's public-address rewrite and sign-in middlewares.
                    AppendRuntimeRouter(builder, route, key, domain.Host, "/", 50, route.RequiresAuthentication,
                        routerName: domainKey, resolver: CustomDomainResolver());
                }
                else
                {
                    AppendRedirectRouter(builder, route, domainKey, domain.Host, primary, CustomDomainResolver());
                }
            }
        }
    }

    private static CustomDomainRoute? PrimaryDomain(RouteTarget route)
        => route.CustomDomains?.FirstOrDefault(domain => domain.IsPrimary);

    private string? CustomDomainResolver()
        => string.IsNullOrWhiteSpace(publishedAppsConfig.CustomDomainCertificateResolver)
            ? publishedAppsConfig.CertificateResolver
            : publishedAppsConfig.CustomDomainCertificateResolver;

    private void AppendRedirectRouter(
        StringBuilder builder, RouteTarget route, string key, string host, CustomDomainRoute primary, string? resolver)
    {
        builder.AppendLine($"    {key}-redirect:");
        builder.AppendLine("      entryPoints:");
        builder.AppendLine("        - websecure");
        builder.AppendLine(TlsLine(resolver));
        builder.AppendLine($"      rule: \"Host(`{host}`)\"");
        builder.AppendLine("      priority: 50");
        builder.AppendLine("      service: \"noop@internal\"");
        builder.AppendLine($"      middlewares: [\"redirect-{route.AppId:N}\"]");
    }

    private static string TlsLine(string? resolver)
        => string.IsNullOrWhiteSpace(resolver)
            ? "      tls: {}"
            : $"      tls: {{ certResolver: {System.Text.Json.JsonSerializer.Serialize(resolver)} }}";

    private void AppendMiddlewares(StringBuilder builder, IReadOnlyCollection<RouteTarget> routes)
    {
        builder.AppendLine("  middlewares:");
        // Routes the proxy does not authenticate (public apps, open paths) still drop any viewer headers the client sent.
        builder.AppendLine("    viewer-strip:");
        builder.AppendLine("      headers:");
        builder.AppendLine("        customRequestHeaders:");
        builder.AppendLine("          X-Automaton-Viewer-Role: \"\"");
        builder.AppendLine("          X-Automaton-Viewer-Token: \"\"");
        builder.AppendLine($"          {AppPageHeaders.CallingAppHeader}: \"\"");
        // The private address always asks for sign-in; the public address only when the app requires it.
        foreach (var route in routes)
        {
            var key = route.IsDefault
                ? $"private-{route.AppId:N}"
                : $"target-{route.DeploymentTargetId:N}";
            AppendRuntimeAuthorization(builder, route, key);

            if (route.RequiresAuthentication && !string.IsNullOrWhiteSpace(route.Slug))
            {
                AppendRuntimeAuthorization(builder, route, $"slug-{route.AppId:N}");
            }
        }

        foreach (var route in routes.Where(route => route.IsDefault))
        {
            var key = $"private-{route.AppId:N}";
            AppendRuntimeRewrite(builder, route, key, "^/(.*)$");
        }

        foreach (var route in routes.Where(route => !route.IsDefault))
        {
            var key = $"target-{route.DeploymentTargetId:N}";
            var prefix = BuildTargetRoutePrefix(route.AppId, route.DeploymentTargetId);
            AppendRuntimeRewrite(builder, route, key, $"^{prefix}(?:/(.*))?$");
        }

        foreach (var route in routes.Where(route => !string.IsNullOrWhiteSpace(route.Slug)))
        {
            var key = $"slug-{route.AppId:N}";
            AppendRuntimeRewrite(builder, route, key, "^/(.*)$");
            if (PrimaryDomain(route) is { } primary)
            {
                builder.AppendLine($"    redirect-{route.AppId:N}:");
                builder.AppendLine("      redirectRegex:");
                builder.AppendLine("        regex: \"^https?://[^/]+/(.*)$\"");
                builder.AppendLine($"        replacement: \"https://{primary.Host}/${{1}}\"");
                builder.AppendLine("        permanent: false");
            }
        }

        foreach (var route in routes.Where(route => route.Gateway is not null)
            .GroupBy(route => route.RuntimeServiceName).Select(group => group.First()))
        {
            builder.AppendLine($"    {route.RuntimeServiceName}-secret:");
            builder.AppendLine("      headers:");
            builder.AppendLine("        customRequestHeaders:");
            builder.AppendLine($"          {RunnerGatewayRegistry.SecretHeader}: {System.Text.Json.JsonSerializer.Serialize(route.Gateway!.Secret)}");
            builder.AppendLine($"          {AppPageHeaders.FrameAncestorsHeader}: \"{frameAncestors}\"");
        }
    }

    private void AppendRuntimeRouter(
        StringBuilder builder,
        RouteTarget route,
        string key,
        string host,
        string pathPrefix,
        int priority,
        bool authenticated,
        string? pathRule = null,
        string? rewriteKey = null,
        string? routerName = null,
        string? resolver = null)
    {
        builder.AppendLine($"    {routerName ?? key}-runtime:");
        builder.AppendLine("      entryPoints:");
        builder.AppendLine("        - websecure");
        builder.AppendLine(TlsLine(resolver ?? publishedAppsConfig.CertificateResolver));
        builder.AppendLine($"      rule: \"Host(`{host}`) && {pathRule ?? $"PathPrefix(`{pathPrefix}`)"}\"");
        builder.AppendLine($"      priority: {priority}");
        builder.AppendLine($"      service: \"{route.RuntimeServiceName}\"");
        var rewrite = rewriteKey ?? $"{key}-rewrite";
        var secret = route.Gateway is null ? string.Empty : $", \"{route.RuntimeServiceName}-secret\"";
        var middlewares = authenticated
            ? $"[\"{key}-auth-headers\", \"{key}-auth\", \"{key}-auth-strip\", \"{rewrite}\"{secret}]"
            : $"[\"viewer-strip\", \"{rewrite}\"{secret}]";
        builder.AppendLine($"      middlewares: {middlewares}");
    }

    private void AppendRuntimeAuthorization(StringBuilder builder, RouteTarget route, string key)
    {
        builder.AppendLine($"    {key}-auth-headers:");
        builder.AppendLine("      headers:");
        builder.AppendLine("        customRequestHeaders:");
        builder.AppendLine($"          X-App-Id: \"{route.AppId}\"");
        builder.AppendLine($"          X-Automaton-Runtime-Auth: \"{publishedAppsConfig.RuntimeProxyAuthKey}\"");
        builder.AppendLine("          X-Automaton-Viewer-Role: \"\"");
        builder.AppendLine("          X-Automaton-Viewer-Token: \"\"");
        builder.AppendLine($"          {AppPageHeaders.CallingAppHeader}: \"\"");
        builder.AppendLine($"    {key}-auth:");
        builder.AppendLine("      forwardAuth:");
        builder.AppendLine($"        address: \"{publishedAppsConfig.ApiBaseUrl.TrimEnd('/')}/internal/runtime/auth\"");
        builder.AppendLine("        trustForwardHeader: true");
        builder.AppendLine("        authRequestHeaders:");
        builder.AppendLine("          - Cookie");
        builder.AppendLine("          - Accept");
        builder.AppendLine("          - Content-Type");
        builder.AppendLine("          - Sec-Fetch-Mode");
        builder.AppendLine("          - X-App-Id");
        builder.AppendLine("          - X-Automaton-Runtime-Auth");
        builder.AppendLine("        authResponseHeaders:");
        builder.AppendLine("          - X-Automaton-Viewer-Role");
        builder.AppendLine("          - X-Automaton-Viewer-Token");
        builder.AppendLine($"    {key}-auth-strip:");
        builder.AppendLine("      headers:");
        builder.AppendLine("        customRequestHeaders:");
        builder.AppendLine("          X-App-Id: \"\"");
        builder.AppendLine("          X-Automaton-Runtime-Auth: \"\"");
    }

    private static void AppendRuntimeRewrite(
        StringBuilder builder,
        RouteTarget route,
        string key,
        string regex)
    {
        builder.AppendLine($"    {key}-rewrite:");
        builder.AppendLine("      replacePathRegex:");
        builder.AppendLine($"        regex: \"{regex}\"");
        builder.AppendLine($"        replacement: \"{BuildRuntimePath(route, "$1")}\"");
    }

    // One service and one secret-header middleware per Runner that is served directly. The proxy sets the header, so a
    // browser cannot send it, and the gateway refuses everything else that is not the Runner's own tunnel.
    private static void AppendGatewayServices(StringBuilder builder, IReadOnlyCollection<RouteTarget> routes)
    {
        var direct = routes.Where(route => route.Gateway is not null)
            .GroupBy(route => route.RuntimeServiceName).Select(group => group.First()).ToList();
        if (direct.Count == 0) return;

        builder.AppendLine("  services:");
        foreach (var route in direct)
        {
            builder.AppendLine($"    {route.RuntimeServiceName}:");
            builder.AppendLine("      loadBalancer:");
            builder.AppendLine("        passHostHeader: true");
            builder.AppendLine("        servers:");
            builder.AppendLine($"          - url: \"{route.Gateway!.Url.ToString().TrimEnd('/')}\"");
        }
    }

    private static string BuildTargetRoutePrefix(Guid appId, Guid deploymentTargetId)
        => PublishedAppHostNames.BuildPrivateTargetPath(appId, deploymentTargetId, false).TrimEnd('/');

    private static string BuildRuntimePath(RouteTarget route, string path)
        => route is { Gateway: not null, IsStaticSite: true }
            ? $"/sites/{route.AppId}/{path}"
            : route.Gateway is not null
            ? $"/apps/{route.AppId}/targets/{route.DeploymentTargetId}/{path}"
            : $"/runtime-tunnel/apps/{route.AppId}/targets/{route.DeploymentTargetId}/{path}";

    private string ResolveRootPath()
    {
        var configuredPath = string.IsNullOrWhiteSpace(publishedAppsConfig.TraefikDynamicConfigRoot)
            ? "AppData/traefik-dynamic"
            : publishedAppsConfig.TraefikDynamicConfigRoot;

        return Path.IsPathRooted(configuredPath)
            ? configuredPath
            : Path.GetFullPath(Path.Combine(environment.ContentRootPath, configuredPath));
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Keep the existing route file intact even if temp cleanup fails.
        }
    }
}
