using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Models;
using Automaton.Api.Services.Interfaces;
using Automaton.Core.Models;
using Automaton.Api.Enums;
using Automaton.Api.Config;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Automaton.Api.Services;

public sealed record AppSecretSummary(string Name, int Version, DateTime UpdatedAtUtc, string Scope = AppSecretScopes.App, string? Description = null);

/// <summary>One declared secret: whether it is filled and which scope provides it. Never carries a value.</summary>
public sealed record AppSecretStatus(string Name, string? Description, string? From, bool Present, string? ProvidedBy, string? Problem, bool Optional = false);

/// <summary>Where a secret lives. Every scope is addressed relative to an app.</summary>
public static class AppSecretScopes
{
    public const string App = "app";
    public const string Project = ApplicationSecretNames.ProjectScope;
    public const string User = ApplicationSecretNames.UserScope;
}

/// <summary>
/// Encrypted secrets for apps: the app's own secrets plus a shared vault per project and per user.
/// An app receives all of its own secrets, and vault secrets only for names it declares in
/// <c>application.secrets</c>. Values are write-only: they are never returned after saving.
/// </summary>
public sealed class AppSecretService(
    ApplicationDbContext db,
    ISecretStore store,
    ISecretProtector protector,
    ResourceAuthorizationService authorization,
    SecretAuditLog? auditLog = null,
    IOptions<PublishedAppsConfig>? publishedApps = null,
    IAppSecretRestartScheduler? restarts = null)
{
    public const string ApiUrlVariable = "AUTOMATON_API_URL";

    /// <summary>A setting default containing this token gets the app's own public address, for example https://blog.apps.example.com.</summary>
    public const string AppAddressToken = "{{app.address}}";

    /// <summary>True when a setting default in the contract uses <see cref="AppAddressToken"/>, so the running app must restart when its address changes.</summary>
    public static bool UsesAppAddress(string? contractJson)
        => contractJson?.Contains(AppAddressToken, StringComparison.Ordinal) == true;

    public const int MaxSecretsPerApp = 50;
    public const int MaxSecretsPerVault = 200;
    public const int MaxValueLength = 16 * 1024;

    public async Task<IReadOnlyList<AppSecretSummary>> ListPersonalAsync(Guid userId, CancellationToken token)
        => await Definitions(new SecretOwner(SecretOwnerTypes.User, userId)).OrderBy(secret => secret.Name)
            .Select(secret => new AppSecretSummary(secret.Name, secret.CurrentVersion, secret.UpdatedAtUtc, AppSecretScopes.User, secret.Description))
            .ToListAsync(token);

    public Task<AppSecretSummary> SetPersonalAsync(Guid userId, string name, string value, string? description, CancellationToken token)
        => SetForOwnerAsync(new SecretOwner(SecretOwnerTypes.User, userId), Guid.Empty, userId, AppSecretScopes.User, name, value, description, token);

    public Task<bool> DeletePersonalAsync(Guid userId, string name, CancellationToken token)
        => DeleteForOwnerAsync(new SecretOwner(SecretOwnerTypes.User, userId), Guid.Empty, userId, AppSecretScopes.User, name, token);

    public Task<IReadOnlyList<AppSecretSummary>> ListAsync(Guid appId, Guid userId, CancellationToken token)
        => ListAsync(appId, userId, AppSecretScopes.App, token);

    public async Task<IReadOnlyList<AppSecretSummary>> ListAsync(Guid appId, Guid userId, string scope, CancellationToken token)
    {
        var owner = await OwnerForManagementAsync(appId, userId, scope, write: false, token);
        return await Definitions(owner)
            .OrderBy(secret => secret.Name)
            .Select(secret => new AppSecretSummary(secret.Name, secret.CurrentVersion, secret.UpdatedAtUtc, scope, secret.Description))
            .ToListAsync(token);
    }

    public Task<AppSecretSummary> SetAsync(Guid appId, Guid userId, string name, string value, CancellationToken token)
        => SetAsync(appId, userId, AppSecretScopes.App, name, value, null, token);

    public async Task<AppSecretSummary> SetAsync(Guid appId, Guid userId, string scope, string name, string value,
        string? description, CancellationToken token)
    {
        var owner = await OwnerForManagementAsync(appId, userId, scope, write: true, token);
        return await SetForOwnerAsync(owner, appId, userId, scope, name, value, description, token);
    }

    private async Task<AppSecretSummary> SetForOwnerAsync(SecretOwner owner, Guid appId, Guid userId, string scope, string name, string value,
        string? description, CancellationToken token)
    {
        description = ValidateInput(name, value, description);
        var limit = scope == AppSecretScopes.App ? MaxSecretsPerApp : MaxSecretsPerVault;
        var exists = await Definitions(owner).AnyAsync(secret => secret.Name == name, token);
        if (!exists && await Definitions(owner).CountAsync(token) >= limit)
            throw new ArgumentException($"At most {limit} secrets are allowed here.", nameof(name));

        var created = await store.CreateVersionAsync(owner, name, value, null, token);
        // Only the newest version is delivered; earlier versions are revoked.
        var earlier = await db.SecretVersions
            .Where(version => version.SecretDefinitionId == created.SecretDefinitionId && version.Id != created.SecretVersionId && version.RevokedAtUtc == null)
            .ToListAsync(token);
        foreach (var version in earlier) version.RevokedAtUtc = DateTime.UtcNow;
        if (description is not null)
        {
            var definition = await db.SecretDefinitions.SingleAsync(secret => secret.Id == created.SecretDefinitionId, token);
            definition.Description = description;
        }
        await db.SaveChangesAsync(token);
        if (auditLog is not null) await auditLog.ChangedAsync(owner, appId, userId, name, created.Version, token);
        await RestartAsync(appId, userId, scope, name, token);
        return new(name, created.Version, DateTime.UtcNow, scope, description);
    }

    private static string? ValidateInput(string name, string value, string? description)
    {
        if (!ApplicationSecretNames.IsValidName(name))
            throw new ArgumentException("Use an environment variable name of capital letters, digits and underscores, not starting with a digit or AUTOMATON_.", nameof(name));
        if (string.IsNullOrEmpty(value) || value.Length > MaxValueLength)
            throw new ArgumentException($"A secret value must be 1 to {MaxValueLength} characters.", nameof(value));
        description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        if (description is not null && (description.Length > ApplicationSecretNames.MaxDescriptionLength || description.Any(char.IsControl)))
            throw new ArgumentException($"A description is one line of at most {ApplicationSecretNames.MaxDescriptionLength} characters.", nameof(description));
        return description;
    }

    public Task<bool> DeleteAsync(Guid appId, Guid userId, string name, CancellationToken token)
        => DeleteAsync(appId, userId, AppSecretScopes.App, name, token);

    public async Task<bool> DeleteAsync(Guid appId, Guid userId, string scope, string name, CancellationToken token)
    {
        var owner = await OwnerForManagementAsync(appId, userId, scope, write: true, token);
        return await DeleteForOwnerAsync(owner, appId, userId, scope, name, token);
    }

    private async Task<bool> DeleteForOwnerAsync(SecretOwner owner, Guid appId, Guid userId, string scope, string name, CancellationToken token)
    {
        var definition = await Definitions(owner).Include(secret => secret.Versions).SingleOrDefaultAsync(secret => secret.Name == name, token);
        if (definition is null) return false;
        db.SecretVersions.RemoveRange(definition.Versions);
        db.SecretDefinitions.Remove(definition);
        await db.SaveChangesAsync(token);
        if (auditLog is not null) await auditLog.ChangedAsync(owner, appId, userId, name, null, token);
        await RestartAsync(appId, userId, scope, name, token);
        return true;
    }

    private async Task RestartAsync(Guid appId, Guid userId, string scope, string name, CancellationToken token)
    {
        if (restarts is null || scope != AppSecretScopes.App) return;
        if (name == AppCatalogInstallService.TokenSecretName && await WithheldAsync(appId, await ContractAsync(appId, token), token) is not null) return;
        restarts.SecretChanged(appId, userId, name);
    }

    /// <summary>The repository token's name when the app's own code does not get it: a Git install that does not ask for it by name.</summary>
    private async Task<string?> WithheldAsync(Guid appId, ApplicationContract contract, CancellationToken token) =>
        await IsGitInstallAsync(appId, token)
            && !(contract.Secrets ?? []).Any(declaration => declaration.Name == AppCatalogInstallService.TokenSecretName)
                ? AppCatalogInstallService.TokenSecretName : null;

    /// <summary>For each declaration, whether a value is available to the app and from which scope.</summary>
    public async Task<IReadOnlyList<AppSecretStatus>> StatusAsync(Guid appId, Guid userId,
        IReadOnlyList<ApplicationSecretDeclaration> declarations, CancellationToken token)
    {
        await EnsureCanUpdateAppAsync(appId, userId, token);
        var contract = new ApplicationContract { Secrets = declarations.ToList() };
        if (ApplicationContractValidator.Validate(contract).FirstOrDefault(error => error.StartsWith("secrets", StringComparison.Ordinal)) is { } invalid)
            throw new ArgumentException(invalid, nameof(declarations));
        var vaults = await VaultsAsync(appId, token);
        var available = await CurrentNamesAsync(vaults, token);
        return declarations.Select(declaration =>
        {
            var (providedBy, problem) = Locate(declaration, vaults, available);
            return new AppSecretStatus(declaration.Name, declaration.Description, declaration.From, providedBy is not null, providedBy, problem, declaration.Optional);
        }).ToList();
    }

    /// <summary>Who or what a delivery of secrets is recorded for in the audit log.</summary>
    public sealed record DeliveryActor(Guid? UserId, Guid? RunnerId);

    /// <summary>
    /// Current secret values for an Action run or runtime start: every app secret, plus vault secrets for
    /// declared names the app does not have itself. Called only by the platform when dispatching, and
    /// recorded in the audit log as one entry listing the names, scopes and versions delivered.
    /// </summary>
    public Task<Dictionary<string, string>> ResolveForExecutionAsync(Guid appId, CancellationToken token)
        => ResolveForExecutionAsync(appId, new DeliveryActor(null, null), token);

    public async Task<Dictionary<string, string>> ResolveForExecutionAsync(Guid appId, DeliveryActor actor, CancellationToken token)
    {
        var resolved = await ResolveForDispatchAsync(appId, token);
        await RecordDeliveryAsync(appId, resolved, actor, token);
        return resolved.Values;
    }

    /// <summary>Secret values and what was delivered, for a caller that records the delivery after its own save.</summary>
    public sealed record ResolvedSecrets(Dictionary<string, string> Values, IReadOnlyList<SecretDelivery> Delivered, IReadOnlyList<string> PlainNames);

    /// <summary>
    /// Resolves secrets without writing the audit log. The audit write saves the shared DbContext, so callers
    /// with pending changes call <see cref="RecordDeliveryAsync"/> after their own save.
    /// </summary>
    public async Task<ResolvedSecrets> ResolveForDispatchAsync(Guid appId, CancellationToken token)
    {
        var (values, delivered, plain) = await ResolveAsync(appId, token);
        return new(values, delivered, plain);
    }

    public Task RecordDeliveryAsync(Guid appId, ResolvedSecrets resolved, DeliveryActor actor, CancellationToken token)
        => auditLog is null ? Task.CompletedTask
            : auditLog.DeliveredAsync(appId, resolved.Delivered, actor.UserId, actor.RunnerId, token);

    /// <summary>Current secret values for a runtime start, only for a target assigned to the requesting Runner.</summary>
    public async Task<Dictionary<string, string>> ResolveForRuntimeAsync(
        Guid appId, Guid deploymentTargetId, Guid runnerId, CancellationToken token)
    {
        var assigned = await db.AppDeploymentTargets.AnyAsync(target =>
            target.Id == deploymentTargetId && target.WebAppId == appId && target.ExecutionRunnerId == runnerId, token);
        if (!assigned)
            throw new UnauthorizedAccessException("The deployment target is not assigned to this Runner.");
        return await ResolveForExecutionAsync(appId, new DeliveryActor(null, runnerId), token);
    }

    /// <summary>Audit history of one vault, addressed like <see cref="ListAsync(Guid, Guid, string, CancellationToken)"/>.</summary>
    public async Task<IReadOnlyList<SecretAuditEntry>> HistoryAsync(Guid appId, Guid userId, string scope, CancellationToken token)
    {
        var owner = await OwnerForManagementAsync(appId, userId, scope, write: false, token);
        return auditLog is null ? [] : await auditLog.HistoryAsync(owner, token);
    }

    private async Task<(Dictionary<string, string> Values, List<SecretDelivery> Delivered, List<string> PlainNames)> ResolveAsync(Guid appId, CancellationToken token)
    {
        var vaults = await VaultsAsync(appId, token);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var delivered = new List<SecretDelivery>();
        var contract = await ContractAsync(appId, token);
        // The server reads a private repository with this token; the app's own code must not get it unless it asks by name.
        var withheld = await WithheldAsync(appId, contract, token);
        foreach (var secret in await CurrentAsync(vaults.App, null, token))
        {
            if (secret.Name == withheld) continue;
            values[secret.Name] = protector.Unprotect(secret.ProtectedValue);
            delivered.Add(new(secret.Name, AppSecretScopes.App, secret.Version));
        }
        var credential = await AppPermissionService.DeliveredCredential(db.AppPermissionApprovals, appId)
            .Select(approval => new { approval.ProtectedKey, approval.Permission }).FirstOrDefaultAsync(token);
        if (credential is { ProtectedKey: not null })
        {
            values[AppPermissionApproval.CredentialVariable] = protector.Unprotect(credential.ProtectedKey);
            delivered.Add(new(AppPermissionApproval.CredentialVariable, "permission", null, credential.Permission));
        }
        await ApplySettingsAsync(appId, contract, values, delivered, token);
        await AddConnectionTokensAsync(appId, contract, values, delivered, token);
        // Lets an app keep per-install data apart (for example a storage prefix); AUTOMATON_ names cannot be declared.
        values["AUTOMATON_APP_ID"] = appId.ToString();
        var plain = (contract.Settings ?? []).Select(setting => setting.Name).Append("AUTOMATON_APP_ID")
            .Concat((contract.Connections ?? []).Select(connection => ApplicationConnections.UrlVariable(connection.Name))).ToList();
        // The server's public API base URL, so apps that call the API need not guess it.
        if (publishedApps?.Value.ApiBaseUrl is { Length: > 0 } apiUrl)
        {
            values[ApiUrlVariable] = apiUrl.TrimEnd('/');
            plain.Add(ApiUrlVariable);
        }
        var wanted = (contract.Secrets ?? []).Where(declaration => !values.ContainsKey(declaration.Name)).ToList();
        if (wanted.Count > 0) await AddVaultSecretsAsync(vaults, wanted, values, delivered, token);
        return (values, delivered, plain);
    }

    private async Task AddConnectionTokensAsync(Guid appId, ApplicationContract contract, Dictionary<string, string> values,
        List<SecretDelivery> delivered, CancellationToken token)
    {
        var declared = (contract.Connections ?? []).Select(connection => connection.Name).ToList();
        if (declared.Count == 0 || publishedApps?.Value.ApiBaseUrl is not { Length: > 0 } apiUrl) return;
        foreach (var row in await db.AppConnections.AsNoTracking()
            .Where(row => row.AppId == appId && declared.Contains(row.Name) && row.ProtectedToken != null).ToListAsync(token))
        {
            var variable = ApplicationConnections.TokenVariable(row.Name);
            values[ApplicationConnections.UrlVariable(row.Name)] = $"{apiUrl.TrimEnd('/')}{AppConnectionGateway.PathPrefix}{row.Id:D}";
            values[variable] = protector.Unprotect(row.ProtectedToken!);
            delivered.RemoveAll(entry => entry.Name == variable);
            delivered.Add(new(variable, "connection", null));
        }
    }

    /// <summary>
    /// A value saved in the settings table wins over an older override in the secret store, which wins over the
    /// declared default. Names declared as secrets are never taken from the settings table.
    /// </summary>
    private async Task ApplySettingsAsync(Guid appId, ApplicationContract contract, Dictionary<string, string> values,
        List<SecretDelivery> delivered, CancellationToken token)
    {
        var declaredSecrets = (contract.Secrets ?? []).Select(secret => secret.Name).ToHashSet(StringComparer.Ordinal);
        var settingNames = (contract.Settings ?? []).Select(setting => setting.Name).Where(name => !declaredSecrets.Contains(name)).ToList();
        var chosen = await db.AppSettingValues.Where(setting => setting.AppId == appId && settingNames.Contains(setting.Name))
            .Select(setting => new { setting.Name, setting.Value }).ToListAsync(token);
        foreach (var setting in chosen)
        {
            values[setting.Name] = setting.Value;
            delivered.RemoveAll(entry => entry.Name == setting.Name && entry.Scope == AppSecretScopes.App);
        }
        string? address = null;
        foreach (var setting in contract.Settings ?? [])
            if (setting.Default is { Length: > 0 } fallback && !values.ContainsKey(setting.Name))
            {
                if (fallback.Contains(AppAddressToken, StringComparison.Ordinal))
                {
                    address ??= await AppAddressAsync(appId, token);
                    if (address is null) continue;
                    fallback = fallback.Replace(AppAddressToken, address, StringComparison.Ordinal);
                }
                values[setting.Name] = fallback;
            }
    }

    /// <summary>
    /// The app's public address without a trailing slash: its primary verified own domain, else its slug on the apps
    /// domain, else its private address on the apps domain (the one every app has before it is public), so an app that
    /// needs its address to start can start straight after install. Null only when the server has no apps domain.
    /// </summary>
    private async Task<string?> AppAddressAsync(Guid appId, CancellationToken token)
    {
        var baseUrl = publishedApps?.Value.PublicBaseUrl;
        var scheme = Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsed) ? parsed.Scheme : "https";
        var primary = await db.AppCustomDomains
            .Where(domain => domain.WebAppId == appId && domain.IsPrimary && domain.LiveAt != null)
            .Select(domain => domain.Host).FirstOrDefaultAsync(token);
        if (primary is not null) return $"https://{primary}";
        if (publishedApps is null) return null;
        var slug = await db.WebApps.Where(app => app.Id == appId).Select(app => app.PublicUrl).FirstOrDefaultAsync(token);
        var appsDomain = publishedApps.Value.PublicBaseUrlHost;
        var host = string.IsNullOrWhiteSpace(slug)
            ? PublishedAppHostNames.BuildPrivateAppHost(appId, appsDomain)
            : PublishedAppHostNames.BuildPublishedAppHost(slug, appsDomain);
        var port = parsed is { IsDefaultPort: false } ? $":{parsed.Port}" : string.Empty;
        return $"{scheme}://{host}{port}";
    }

    private async Task AddVaultSecretsAsync(AppVaults vaults, List<ApplicationSecretDeclaration> wanted,
        Dictionary<string, string> values, List<SecretDelivery> delivered, CancellationToken token)
    {
        var available = await CurrentNamesAsync(vaults, token);
        var sources = new List<(string Name, SecretOwner Owner, string SourceName)>();
        foreach (var declaration in wanted)
            if (Source(declaration, vaults, available) is { } source)
                sources.Add((declaration.Name, source.Owner, source.Name));
        foreach (var group in sources.GroupBy(source => source.Owner))
        {
            var current = (await CurrentAsync(group.Key, group.Select(source => source.SourceName).ToHashSet(StringComparer.Ordinal), token))
                .ToDictionary(secret => secret.Name, StringComparer.Ordinal);
            var scope = group.Key.OwnerType == SecretOwnerTypes.Project ? AppSecretScopes.Project : AppSecretScopes.User;
            foreach (var source in group)
                if (current.TryGetValue(source.SourceName, out var secret))
                {
                    values[source.Name] = protector.Unprotect(secret.ProtectedValue);
                    delivered.Add(new(source.Name, scope, secret.Version, source.SourceName == source.Name ? null : source.SourceName));
                }
        }
    }

    /// <summary>Stages removal of every secret of an app; the caller saves with the app deletion.</summary>
    public static async Task RemoveAllForAppAsync(ApplicationDbContext db, Guid appId, CancellationToken token)
    {
        var definitions = await db.SecretDefinitions.Include(secret => secret.Versions)
            .Where(secret => secret.OwnerType == SecretOwnerTypes.App && secret.OwnerId == appId)
            .ToListAsync(token);
        db.SecretVersions.RemoveRange(definitions.SelectMany(secret => secret.Versions));
        db.SecretDefinitions.RemoveRange(definitions);
    }

    /// <summary>
    /// The vaults an app may draw from. The project vault applies only to an app in exactly one project;
    /// the user vault only to a personal app (no project, one owner), so nobody who can change the app's
    /// code can pull another person's personal secrets into it.
    /// </summary>
    private sealed record AppVaults(SecretOwner App, SecretOwner? Project, SecretOwner? User, string? ProjectProblem, string? UserProblem);

    private async Task<AppVaults> VaultsAsync(Guid appId, CancellationToken token)
    {
        var projects = await db.ProjectApps.Where(link => link.WebAppId == appId)
            .Select(link => new { link.ProjectId, IsActive = link.Project != null && link.Project.IsActive })
            .Distinct().ToListAsync(token);
        var owners = await db.WebAppUsers.Where(user => user.WebAppId == appId).Select(user => user.UserId).Distinct().ToListAsync(token);
        var project = projects.Count == 1 && projects[0].IsActive ? new SecretOwner(SecretOwnerTypes.Project, projects[0].ProjectId) : null;
        var user = projects.Count == 0 && owners.Count == 1 ? new SecretOwner(SecretOwnerTypes.User, owners[0]) : null;
        return new(new SecretOwner(SecretOwnerTypes.App, appId), project, user,
            projects.Count switch { 0 => "the app is not in a project", 1 when !projects[0].IsActive => "the project was deleted", 1 => null, _ => "the app is in more than one project" },
            projects.Count > 0 ? "user vaults apply only to personal apps, not project apps"
                : owners.Count == 1 ? null : "user vaults apply only to apps with a single owner");
    }

    private async Task<SecretOwner> OwnerForManagementAsync(Guid appId, Guid userId, string scope, bool write, CancellationToken token)
    {
        await EnsureCanUpdateAppAsync(appId, userId, token);
        switch (scope)
        {
            case AppSecretScopes.App:
                return new(SecretOwnerTypes.App, appId);
            case AppSecretScopes.Project:
                var vaults = await VaultsAsync(appId, token);
                if (vaults.Project is null)
                    throw new ArgumentException($"This app has no project vault: {vaults.ProjectProblem}.", nameof(scope));
                var minimum = write ? ProjectRole.Developer : ProjectRole.Viewer;
                if (!await authorization.HasRoleInProjectAsync(vaults.Project.OwnerId, userId, minimum, token))
                    throw new UnauthorizedAccessException(write
                        ? "Only project administrators and developers can change the project's secrets."
                        : "Only project members can list the project's secrets.");
                return vaults.Project;
            case AppSecretScopes.User:
                // Always the caller's own vault.
                return new(SecretOwnerTypes.User, userId);
            default:
                throw new ArgumentException("The scope must be app, project or user.", nameof(scope));
        }
    }

    private static (string? ProvidedBy, string? Problem) Locate(
        ApplicationSecretDeclaration declaration, AppVaults vaults, IReadOnlyDictionary<SecretOwner, HashSet<string>> available)
    {
        if (available[vaults.App].Contains(declaration.Name)) return (AppSecretScopes.App, null);
        if (Source(declaration, vaults, available) is { } source)
            return (source.Owner.OwnerType == SecretOwnerTypes.Project ? AppSecretScopes.Project : AppSecretScopes.User, null);
        if (ApplicationSecretNames.TryParseFrom(declaration.From, out var scope, out var name))
        {
            var problem = scope == AppSecretScopes.Project ? vaults.ProjectProblem : vaults.UserProblem;
            return (null, problem ?? $"{name} is not set in the {scope} vault");
        }
        if (vaults.ProjectProblem == "the project was deleted") return (null, vaults.ProjectProblem);
        return (null, "not set");
    }

    private static (SecretOwner Owner, string Name)? Source(
        ApplicationSecretDeclaration declaration, AppVaults vaults, IReadOnlyDictionary<SecretOwner, HashSet<string>> available)
    {
        if (ApplicationSecretNames.TryParseFrom(declaration.From, out var scope, out var name))
        {
            var owner = scope == AppSecretScopes.Project ? vaults.Project : vaults.User;
            return owner is not null && available[owner].Contains(name) ? (owner, name) : null;
        }
        foreach (var owner in new[] { vaults.Project, vaults.User })
            if (owner is not null && available[owner].Contains(declaration.Name))
                return (owner, declaration.Name);
        return null;
    }

    private async Task<Dictionary<SecretOwner, HashSet<string>>> CurrentNamesAsync(AppVaults vaults, CancellationToken token)
    {
        var result = new Dictionary<SecretOwner, HashSet<string>>();
        foreach (var owner in new[] { vaults.App, vaults.Project, vaults.User })
            if (owner is not null)
                result[owner] = (await CurrentAsync(owner, null, token)).Select(secret => secret.Name).ToHashSet(StringComparer.Ordinal);
        return result;
    }

    /// <summary>Current values of the app's own secret-store entries with these names (older plain-setting overrides), for moving them to the settings store.</summary>
    internal async Task<Dictionary<string, string>> ReadAppOverridesAsync(Guid appId, HashSet<string> names, CancellationToken token)
    {
        var vaults = await VaultsAsync(appId, token);
        return (await CurrentAsync(vaults.App, names, token)).ToDictionary(secret => secret.Name, secret => protector.Unprotect(secret.ProtectedValue), StringComparer.Ordinal);
    }

    /// <summary>The caller's own user-vault secret by name, or null; the value stays on the server.</summary>
    internal Task<string?> ReadUserSecretAsync(Guid userId, string name, CancellationToken token)
        => ReadOneAsync(new SecretOwner(SecretOwnerTypes.User, userId), name, token);

    internal Task<bool> IsGitInstallAsync(Guid appId, CancellationToken token)
        => db.WebApps.AnyAsync(app => app.Id == appId && app.InstalledFromRepo != null, token);

    internal Task<string?> ReadAppSecretAsync(Guid appId, string name, CancellationToken token)
        => ReadOneAsync(new SecretOwner(SecretOwnerTypes.App, appId), name, token);

    private async Task<string?> ReadOneAsync(SecretOwner owner, string name, CancellationToken token)
    {
        var current = await CurrentAsync(owner, [name], token);
        return current.Count == 0 ? null : protector.Unprotect(current[0].ProtectedValue);
    }

    private sealed record CurrentSecret(string Name, string ProtectedValue, int Version);

    /// <summary>The current, unrevoked, unexpired version of each secret of an owner, optionally by name.</summary>
    private async Task<List<CurrentSecret>> CurrentAsync(SecretOwner owner, HashSet<string>? names, CancellationToken token)
    {
        var now = DateTime.UtcNow;
        var definitions = Definitions(owner);
        if (names is not null) definitions = definitions.Where(secret => names.Contains(secret.Name));
        var current = await definitions.SelectMany(secret => secret.Versions
                .Where(version => version.Version == secret.CurrentVersion && version.RevokedAtUtc == null
                    && (version.ExpiresAtUtc == null || version.ExpiresAtUtc > now))
                .Select(version => new { secret.Name, version.ProtectedValue, version.Version }))
            .ToListAsync(token);
        return current.Select(secret => new CurrentSecret(secret.Name, secret.ProtectedValue, secret.Version)).ToList();
    }

    internal async Task<ApplicationContract> ContractAsync(Guid appId, CancellationToken token)
    {
        var json = await db.WebApps.Where(app => app.Id == appId).Select(app => app.ApplicationContractJson).SingleOrDefaultAsync(token);
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return ApplicationContractSerialization.Deserialize(json); }
        catch (Exception exception) when (exception is InvalidOperationException or System.Text.Json.JsonException)
        {
            // A stored contract that no longer validates declares nothing; app secrets still apply.
            return new();
        }
    }

    private IQueryable<SecretDefinition> Definitions(SecretOwner owner)
    {
        var (type, id) = (owner.OwnerType, owner.OwnerId);
        return db.SecretDefinitions.Where(secret => secret.OwnerType == type && secret.OwnerId == id && secret.DeletedAtUtc == null);
    }

    private async Task EnsureCanUpdateAppAsync(Guid appId, Guid userId, CancellationToken token)
    {
        if (!await authorization.CanUpdateAppAsync(appId, userId, token))
            throw new UnauthorizedAccessException("You do not have permission to manage this app's secrets.");
    }
}
