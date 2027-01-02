using Automaton.Core.Models;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Authentication;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.AiGuidance;
using Automaton.Cli.Models;

namespace Automaton.Cli.Services;

/// <summary>
/// Thin HTTP client wrapper over the Automaton REST API.
/// All methods throw on non-success status codes.
/// </summary>
public class AutomatonApiClient : IDisposable
{
    private readonly HttpClient _http;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive  = true,
        PropertyNamingPolicy         = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition       = JsonIgnoreCondition.WhenWritingNull
    };

    public AutomatonApiClient(string serverUrl, string? apiKey = null)
    {
        _http = new HttpClient
        {
            BaseAddress = new Uri(serverUrl.TrimEnd('/') + "/"),
            Timeout     = TimeSpan.FromMinutes(5)
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            _http.DefaultRequestHeaders.Add("X-API-Key", apiKey);
        }
    }

    public AutomatonApiClient(HttpClient httpClient, string? apiKey = null)
    {
        _http = httpClient;
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            _http.DefaultRequestHeaders.Add("X-API-Key", apiKey);
        }
    }

    // ── Apps ──────────────────────────────────────────────────────────────────

    public async Task<(string appId, string name)> CreateAppAsync(string name, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { name }, JsonOptions);
        using var resp = await PostJsonAsync("api/apps", payload, ct);
        await EnsureSuccessAsync(resp);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        var appId  = root.GetProperty("id").GetString()!;
        var appName = root.TryGetProperty("name", out var n) ? n.GetString()! : name;
        return (appId, appName);
    }

    public async Task<JsonElement> GetAppAsync(string appId, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"api/apps/{appId}", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task DeleteAppAsync(string appId, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"api/apps/{Uri.EscapeDataString(appId)}", ct);
        await EnsureSuccessAsync(resp);
    }

    /// <summary>Administrator: deletes an app whose Runner is offline for good; returns the host cleanup that was skipped.</summary>
    public async Task<IReadOnlyList<string>> DeleteAppAbandoningOfflineRuntimesAsync(string appId, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"api/apps/{Uri.EscapeDataString(appId)}?abandonOfflineRuntimes=true", ct);
        await EnsureSuccessAsync(resp);
        return await ReadSkippedHostCleanupAsync(resp, ct);
    }

    private static async Task<IReadOnlyList<string>> ReadSkippedHostCleanupAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        var body = await ReadJsonAsync(resp, ct);
        return body.TryGetProperty("skippedHostCleanup", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(item => item.GetString() ?? "").ToList()
            : [];
    }

    /// <summary>Pauses (POST /api/apps/{id}/pause) or resumes (POST /api/apps/{id}/resume) an app.</summary>
    public async Task<JsonElement> SetAppPausedAsync(string appId, bool paused, CancellationToken ct = default, string? reason = null)
    {
        using var resp = await _http.PostAsync(
            $"api/apps/{Uri.EscapeDataString(appId)}/{(paused ? "pause" : "resume")}",
            paused && !string.IsNullOrWhiteSpace(reason) ? JsonContent.Create(new { reason }) : null, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> GetAppByIdOrSlugAsync(string identifier, CancellationToken ct = default)
    {
        var value = identifier.Trim();
        if (Guid.TryParse(value, out _))
        {
            return await GetAppAsync(value, ct);
        }

        var apps = await ListAppsAsync(ct);
        var appId = FindAppIdBySlug(apps, value);
        if (appId != null) return await GetAppAsync(appId, ct);

        throw new InvalidOperationException(
            $"App '{value}' was not found. Use an app ID or exact slug for an app you can access; project apps may require an app ID.");
    }

    private static string? FindAppIdBySlug(JsonElement apps, string slug)
    {
        if (apps.ValueKind != JsonValueKind.Array) return null;
        foreach (var app in apps.EnumerateArray())
        {
            if (!string.Equals(GetStringProperty(app, "publicUrl"), slug, StringComparison.OrdinalIgnoreCase)) continue;
            var appId = GetStringProperty(app, "id");
            if (!Guid.TryParse(appId, out _))
                throw new InvalidOperationException($"The app list returned an invalid ID for slug '{slug}'.");
            return appId;
        }
        return null;
    }

    private static string? GetStringProperty(JsonElement item, string propertyName)
        => item.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    public async Task<IReadOnlyList<DeploymentTargetInfo>> ListDeploymentTargetsAsync(
        string appId,
        CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"api/apps/{appId}/targets", ct);
        await EnsureSuccessAsync(resp);
        return JsonSerializer.Deserialize<List<DeploymentTargetInfo>>(
            await resp.Content.ReadAsStringAsync(ct),
            JsonOptions) ?? [];
    }

    public async Task<DeploymentTargetInfo> CreateDeploymentTargetAsync(
        string appId,
        string name,
        string slug,
        string? runnerId,
        CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { name, slug, runnerId }, JsonOptions);
        using var resp = await PostJsonAsync($"api/apps/{appId}/targets", payload, ct);
        await EnsureSuccessAsync(resp);
        return JsonSerializer.Deserialize<DeploymentTargetInfo>(
            await resp.Content.ReadAsStringAsync(ct),
            JsonOptions) ?? throw new InvalidOperationException("Target response was empty.");
    }

    public async Task MakeDeploymentTargetDefaultAsync(
        string appId,
        string targetId,
        CancellationToken ct = default)
    {
        using var resp = await PostJsonAsync(
            $"api/apps/{appId}/targets/{targetId}/make-default", "{}", ct);
        await EnsureSuccessAsync(resp);
    }

    public async Task AssignDeploymentTargetRunnerAsync(
        string appId,
        string targetId,
        string? runnerId,
        bool cleanupDeployedRuntime = false,
        CancellationToken ct = default,
        bool abandonOfflineRuntime = false)
    {
        var payload = JsonSerializer.Serialize(
            new { runnerId, cleanupDeployedRuntime, abandonOfflineRuntime },
            JsonOptions);
        using var resp = await PostJsonAsync(
            $"api/apps/{appId}/targets/{targetId}/assign-runner", payload, ct);
        await EnsureSuccessAsync(resp);
    }

    public async Task DeleteDeploymentTargetAsync(
        string appId,
        string targetId,
        CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync(
            $"api/apps/{appId}/targets/{targetId}", ct);
        await EnsureSuccessAsync(resp);
    }

    public async Task<JsonElement> GetUserProfileAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("api/User/GetUserProfile", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> ListAppsAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("api/apps", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> ListNotificationsAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("api/notifications", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task AcknowledgeNotificationAsync(string key, CancellationToken ct = default)
    {
        using var resp = await _http.PutAsync($"api/notifications/{Uri.EscapeDataString(key)}/acknowledgement", null, ct);
        await EnsureSuccessAsync(resp);
    }

    internal async Task<IReadOnlyList<AppInventoryItem>> ListAppInventoryAsync(CancellationToken ct = default)
        => (await ListAppsAsync(ct)).Deserialize<AppInventoryItem[]>(JsonOptions) ?? [];

    internal async Task<InstallationSummary> GetInstallationSummaryAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync("api/install/summary", ct);
        await EnsureSuccessAsync(response);
        return (await ReadJsonAsync(response, ct)).Deserialize<InstallationSummary>(JsonOptions)
            ?? throw new InvalidOperationException("Installation summary response was empty.");
    }

    internal async Task<ServerUpdateStatus> GetServerUpdateAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync("api/install/update", ct);
        await EnsureSuccessAsync(response);
        return (await ReadJsonAsync(response, ct)).Deserialize<ServerUpdateStatus>(JsonOptions)
            ?? throw new InvalidOperationException("Server update response was empty.");
    }

    internal async Task StartServerUpdateAsync(string version, bool allowDowngrade = false, CancellationToken ct = default)
    {
        using var response = await PostJsonAsync("api/install/update", JsonSerializer.Serialize(new { version, allowDowngrade }, JsonOptions), ct);
        await EnsureSuccessAsync(response);
    }

    internal async Task<ServerBackupStatus> GetServerBackupsAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync("api/install/backups", ct);
        await EnsureSuccessAsync(response);
        return (await ReadJsonAsync(response, ct)).Deserialize<ServerBackupStatus>(JsonOptions)
            ?? throw new InvalidOperationException("Server backup response was empty.");
    }

    internal async Task StartServerBackupAsync(CancellationToken ct = default)
    {
        using var response = await PostJsonAsync("api/install/backups", "{}", ct);
        await EnsureSuccessAsync(response);
    }

    internal async Task<JsonElement> GetRestoreCheckAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync("api/Install/backups/restore-check", ct);
        await EnsureSuccessAsync(response);
        return await ReadJsonAsync(response, ct);
    }

    internal async Task SetRestoreCheckAsync(bool enabled, string schedule, CancellationToken ct = default)
    {
        using var response = await _http.PutAsync("api/Install/backups/restore-check",
            new StringContent(JsonSerializer.Serialize(new { enabled, schedule }, JsonOptions), Encoding.UTF8, "application/json"), ct);
        await EnsureSuccessAsync(response);
    }

    internal async Task StartRestoreCheckAsync(CancellationToken ct = default)
    {
        using var response = await PostJsonAsync("api/Install/backups/restore-check/run", "{}", ct);
        await EnsureSuccessAsync(response);
    }

    /// <summary>Asks the server for a one-time password link for an administrator; the setup token is the proof of root on the server.</summary>
    internal async Task<(string Url, DateTimeOffset ExpiresAt)> CreatePasswordLinkAsync(string email, string setupToken, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/install/password-link")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { email }, JsonOptions), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Automaton-Setup-Token", setupToken);
        using var response = await _http.SendAsync(request, ct);
        await EnsureSuccessAsync(response);
        var body = await ReadJsonAsync(response, ct);
        return (body.GetProperty("url").GetString() ?? throw new InvalidOperationException("The server returned no link."),
            body.GetProperty("expiresAt").GetDateTimeOffset());
    }

    /// <summary>
    /// The API's /health status ("ok") and the release (server-vX.Y.Z). Current servers keep the release out of the
    /// anonymous /health, so it comes from the signed-in version endpoint; null when that is not available.
    /// </summary>
    internal async Task<(string Status, string? Version)> GetHealthReportAsync(CancellationToken ct = default)
    {
        var (status, version) = await GetHealthStatusAsync(ct);
        return (status, version ?? await TryGetServerVersionAsync(ct));
    }

    internal async Task<string> GetHealthAsync(CancellationToken ct = default) => (await GetHealthStatusAsync(ct)).Status;

    private async Task<(string Status, string? Version)> GetHealthStatusAsync(CancellationToken ct)
    {
        using var response = await _http.GetAsync("health", ct);
        await EnsureSuccessAsync(response);
        return ParseHealth(await response.Content.ReadAsStringAsync(ct));
    }

    private async Task<string?> TryGetServerVersionAsync(CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync("api/install/version", ct);
            if (!response.IsSuccessStatusCode) return null;
            var body = await ReadJsonAsync(response, ct);
            var version = body.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() : null;
            if (string.IsNullOrEmpty(version)) return null;
            return version.StartsWith("server-v", StringComparison.Ordinal) ? version : "server-v" + version;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Older servers answer a plain "ok" or also carry the version: {"status":"ok","version":"server-vX.Y.Z"}.</summary>
    internal static (string Status, string? Version) ParseHealth(string body)
    {
        body = body.Trim();
        if (!body.StartsWith('{')) return (body, null);
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var status = root.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            var version = root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return (status ?? body, version);
        }
        catch (JsonException)
        {
            return (body, null);
        }
    }

    public async Task<JsonElement> RunAppActionAsync(string appId, string actionKey, JsonElement input, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { input }, JsonOptions);
        using var resp = await PostJsonAsync($"api/apps/{appId}/actions/{Uri.EscapeDataString(actionKey)}/executions", payload, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> ListActionWebhooksAsync(string appId, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"api/apps/{appId}/action-webhooks", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> CreateActionWebhookAsync(string appId, string actionKey, string name, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { actionKey, name }, JsonOptions);
        using var resp = await PostJsonAsync($"api/apps/{appId}/action-webhooks", payload, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> RotateActionWebhookAsync(string appId, Guid webhookId, CancellationToken ct = default)
    {
        using var resp = await PostJsonAsync($"api/apps/{appId}/action-webhooks/{webhookId}/rotate", "{}", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task DeleteActionWebhookAsync(string appId, Guid webhookId, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"api/apps/{appId}/action-webhooks/{webhookId}", ct);
        await EnsureSuccessAsync(resp);
    }

    public async Task<JsonElement> GetAppActionExecutionAsync(string appId, Guid executionId, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"api/apps/{appId}/action-executions/{executionId}", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> GetAppActionArtifactAsync(string appId, Guid executionId, bool result, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"api/apps/{appId}/action-executions/{executionId}/{(result ? "result" : "logs")}", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> CancelAppActionExecutionAsync(string appId, Guid executionId, CancellationToken ct = default)
    {
        using var resp = await PostJsonAsync($"api/apps/{appId}/action-executions/{executionId}/cancel", "{}", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> ListAppActionVersionsAsync(string appId, string actionKey, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"api/apps/{appId}/actions/{Uri.EscapeDataString(actionKey)}/versions", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> RestoreAppActionVersionAsync(string appId, string actionKey, string version, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { version }, JsonOptions);
        using var resp = await PostJsonAsync($"api/apps/{appId}/actions/{Uri.EscapeDataString(actionKey)}/rollback", payload, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> DeleteAppActionVersionAsync(string appId, string actionKey, string version, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"api/apps/{appId}/actions/{Uri.EscapeDataString(actionKey)}/versions/{Uri.EscapeDataString(version)}", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> ListSecretsAsync(string appId, string scope, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"api/apps/{appId}/secrets?scope={Uri.EscapeDataString(scope)}", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> ListPersonalSecretsAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("api/user/secrets", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> SetPersonalSecretAsync(string name, string value, string? description, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { value, description }, JsonOptions);
        using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        using var resp = await _http.PutAsync($"api/user/secrets/{Uri.EscapeDataString(name)}", content, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<bool> DeletePersonalSecretAsync(string name, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"api/user/secrets/{Uri.EscapeDataString(name)}", ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return false;
        await EnsureSuccessAsync(resp);
        return true;
    }

    public async Task<JsonElement> SetSecretAsync(string appId, string scope, string name, string value, string? description, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { value, description }, JsonOptions);
        using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        using var resp = await _http.PutAsync($"api/apps/{appId}/secrets/{Uri.EscapeDataString(name)}?scope={Uri.EscapeDataString(scope)}", content, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    /// <summary>Saves a plain app setting where Studio can show its value (not the write-only secret store).</summary>
    public async Task<JsonElement> SetSettingValueAsync(string appId, string name, string value, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { value }, JsonOptions);
        using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        using var resp = await _http.PutAsync($"api/apps/{appId}/setting-values/{Uri.EscapeDataString(name)}", content, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    /// <summary>Deletes a secret; false when it did not exist.</summary>
    public async Task<bool> DeleteSecretAsync(string appId, string scope, string name, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"api/apps/{appId}/secrets/{Uri.EscapeDataString(name)}?scope={Uri.EscapeDataString(scope)}", ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return false;
        await EnsureSuccessAsync(resp);
        return true;
    }

    /// <summary>The app's requested permissions, their approval state and the administrator approval link.</summary>
    public async Task<JsonElement> GetPermissionsAsync(string appId, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"api/apps/{appId}/permissions", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    /// <summary>Apps with permissions waiting for an administrator (needs an admin-scoped key or an administrator login).</summary>
    public async Task<JsonElement> GetPendingPermissionsAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("api/admin/app-permissions/pending", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public Task<JsonElement> GetWaitingConnectionsAsync() => GetJsonAsync("api/admin/app-connections");

    public Task<JsonElement> GetConnectionsAsync(string appId) => GetJsonAsync($"api/apps/{Uri.EscapeDataString(appId)}/connections");

    public Task ChooseConnectionAppAsync(string appId, string name, string otherAppId)
        => SendConnectionAsync(HttpMethod.Put, appId, name, "/app", new { appId = otherAppId });

    public Task DecideConnectionAsync(string appId, string name, bool approved, string fingerprint)
        => SendConnectionAsync(HttpMethod.Put, appId, name, "/decision", new { approved, fingerprint });

    public Task RenewConnectionTokenAsync(string appId, string name) => SendConnectionAsync(HttpMethod.Post, appId, name, "/token", null);

    public Task RemoveConnectionAsync(string appId, string name) => SendConnectionAsync(HttpMethod.Delete, appId, name, "", null);

    private async Task<JsonElement> GetJsonAsync(string path)
    {
        using var resp = await _http.GetAsync(path);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, CancellationToken.None);
    }

    private async Task SendConnectionAsync(HttpMethod method, string appId, string name, string action, object? body)
    {
        using var request = new HttpRequestMessage(method, $"api/apps/{Uri.EscapeDataString(appId)}/connections/{Uri.EscapeDataString(name)}{action}");
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(request);
        await EnsureSuccessAsync(resp);
    }

    /// <summary>Approves or rejects one app permission as an administrator.</summary>
    public async Task<JsonElement> SetAppPermissionApprovalAsync(string appId, string permission, bool approved, CancellationToken ct = default)
    {
        var content = new StringContent(JsonSerializer.Serialize(new { approved }, JsonOptions), Encoding.UTF8, "application/json");
        using var resp = await _http.PutAsync($"api/admin/apps/{Uri.EscapeDataString(appId)}/permissions/{Uri.EscapeDataString(permission)}", content, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    /// <summary>The machines an app may maintain (runner:maintain) as an administrator sees them.</summary>
    public async Task<JsonElement> GetRunnerPermissionsAsync(string appId, string permission = "runner:maintain", CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"api/admin/apps/{Uri.EscapeDataString(appId)}/runner-permissions?permission={Uri.EscapeDataString(permission)}", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> SetRunnerPermissionApprovalAsync(string appId, string runnerId, bool approved, string permission = "runner:maintain", CancellationToken ct = default)
    {
        var content = new StringContent(JsonSerializer.Serialize(new { approved }, JsonOptions), Encoding.UTF8, "application/json");
        using var resp = await _http.PutAsync($"api/admin/apps/{Uri.EscapeDataString(appId)}/runner-permissions/{Uri.EscapeDataString(runnerId)}?permission={Uri.EscapeDataString(permission)}", content, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    /// <summary>Who can open the app: audience (me, people, team, server, internet) and the chosen people.</summary>
    public async Task<JsonElement> GetSharingAsync(string appId, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"api/apps/{appId}/sharing", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> SetSharingAsync(
        string appId, string audience, string? publicUrl, string? teamId = null, bool? listed = null, CancellationToken ct = default)
    {
        var content = new StringContent(JsonSerializer.Serialize(new { audience, publicUrl, teamId, listed }, JsonOptions), Encoding.UTF8, "application/json");
        using var resp = await _http.PutAsync($"api/apps/{appId}/sharing", content, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> AddSharedPersonAsync(string appId, string email, CancellationToken ct = default)
    {
        using var resp = await PostJsonAsync($"api/apps/{appId}/sharing/people", JsonSerializer.Serialize(new { email }, JsonOptions), ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> RemoveSharedPersonAsync(string appId, string userId, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"api/apps/{appId}/sharing/people/{Uri.EscapeDataString(userId)}", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> GetSecretStatusAsync(string appId, IReadOnlyList<ApplicationSecretDeclaration> secrets, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { secrets }, JsonOptions);
        using var resp = await PostJsonAsync($"api/apps/{appId}/secrets/status", payload, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<string> CreateRuntimeLaunchAsync(string appId, CancellationToken ct = default)
    {
        using var resp = await PostJsonAsync($"api/apps/{appId}/runtime-launch", "{}", ct);
        await EnsureSuccessAsync(resp);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.GetProperty("runtimeToken").GetString()
            ?? throw new InvalidOperationException("Runtime launch response did not include a runtimeToken.");
    }

    public async Task<JsonElement> CreateApiKeyAsync(string name, string? description, int scope, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { name, description, scope }, JsonOptions);
        using var resp = await PostJsonAsync("api/ApiKeys", payload, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    /// <summary>Signs in with email and password and returns a short-lived access token (never stored).</summary>
    public async Task<string> SignInWithPasswordAsync(string email, string password, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { email, password }, JsonOptions);
        using var resp = await PostJsonAsync("api/Account/LoginUser", payload, ct);
        await EnsureSuccessAsync(resp);
        var json = await ReadJsonAsync(resp, ct);
        return json.TryGetProperty("accessToken", out var token) && !string.IsNullOrEmpty(token.GetString())
            ? token.GetString()!
            : throw new InvalidOperationException("Sign-in did not return an access token.");
    }

    /// <summary>Creates an API key as the user behind <paramref name="accessToken"/> (a password sign-in).</summary>
    public async Task<JsonElement> CreateApiKeyWithAccessTokenAsync(string accessToken, string name, int scope, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { name, scope }, JsonOptions);
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/ApiKeys")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        using var resp = await _http.SendAsync(request, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> GetApiKeysWithAccessTokenAsync(string accessToken, CancellationToken ct = default)
    {
        using var resp = await SendWithAccessTokenAsync(HttpMethod.Get, "api/ApiKeys", accessToken, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    /// <summary>False when the user has no key with this ID.</summary>
    public async Task<bool> DeleteApiKeyWithAccessTokenAsync(string accessToken, Guid id, CancellationToken ct = default)
    {
        using var resp = await SendWithAccessTokenAsync(HttpMethod.Delete, $"api/ApiKeys/{id}", accessToken, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return false;
        await EnsureSuccessAsync(resp);
        return true;
    }

    private async Task<HttpResponseMessage> SendWithAccessTokenAsync(HttpMethod method, string path, string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        return await _http.SendAsync(request, ct);
    }

    public async Task<CliAuthorizationResponse> CreateCliAuthorizationRequestAsync(string deviceName, CancellationToken ct = default, string? scope = null)
    {
        var payload = JsonSerializer.Serialize(new { deviceName, scope }, JsonOptions);
        using var resp = await PostJsonAsync("api/cli-auth/requests", payload, ct);
        await EnsureSuccessAsync(resp);
        var json = await ReadJsonAsync(resp, ct);
        return new CliAuthorizationResponse(
            json.GetProperty("requestId").GetGuid(),
            json.GetProperty("userCode").GetString()!,
            json.GetProperty("verifier").GetString()!,
            json.GetProperty("verificationUrl").GetString()!,
            json.GetProperty("expiresIn").GetInt32(),
            json.GetProperty("pollInterval").GetInt32());
    }

    public async Task<JsonElement> PollCliAuthorizationAsync(Guid requestId, string verifier, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { verifier }, JsonOptions);
        while (true)
        {
            using var resp = await PostJsonAsync($"api/cli-auth/requests/{requestId}/poll", payload, ct);
            if (resp.StatusCode != System.Net.HttpStatusCode.TooManyRequests)
            {
                await EnsureSuccessAsync(resp);
                return await ReadJsonAsync(resp, ct);
            }

            var retryAfter = resp.Headers.RetryAfter;
            var delay = retryAfter?.Delta
                ?? (retryAfter?.Date - DateTimeOffset.UtcNow)
                ?? TimeSpan.FromSeconds(60);
            await Task.Delay(delay < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delay, ct);
        }
    }

    public async Task CompleteCliAuthorizationAsync(Guid requestId, string verifier, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { verifier }, JsonOptions);
        using var resp = await PostJsonAsync($"api/cli-auth/requests/{requestId}/complete", payload, ct);
        await EnsureSuccessAsync(resp);
    }

    // ── File upload ───────────────────────────────────────────────────────────

    /// <summary>
    /// Upload a zip archive to the app. clean=true wipes existing files first.
    /// </summary>
    public async Task<JsonElement> DeployPackageAsync(
        string appId,
        Stream zipStream,
        bool clean = false,
        string? targetSlug = null,
        CancellationToken ct = default)
    {
        DeployPackageSizeCheck.EnsureWithinLimit(zipStream);
        var packageBytes = GetPackageBytes(zipStream);
        using var content = new MultipartFormDataContent();
        var streamContent = new StreamContent(zipStream);
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        content.Add(streamContent, "file", "deploy-package.zip");

        var url = BuildDeployPackageUrl(appId, clean, targetSlug);
        var correlationId = Guid.NewGuid().ToString("N");
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = content
        };
        request.Headers.TryAddWithoutValidation("X-Automaton-Correlation-Id", correlationId);
        // Ask the server to answer before the body is sent, so an early 400 and its reason arrive
        // instead of a connection reset in the middle of the upload. The body is never sent twice.
        request.Headers.ExpectContinue = true;

        using var resp = await SendUploadRequestAsync(request, url, packageBytes, correlationId, ct);
        return await WaitForDeploymentResultAsync(appId, resp, ct);
    }

    private static string BuildDeployPackageUrl(string appId, bool clean, string? targetSlug)
    {
        var query = new List<string>();
        if (clean) query.Add("clean=true");
        if (!string.IsNullOrWhiteSpace(targetSlug)) query.Add($"targetSlug={Uri.EscapeDataString(targetSlug)}");
        var queryString = query.Count == 0 ? "" : $"?{string.Join("&", query)}";
        return $"api/apps/{appId}/deploy-package{queryString}";
    }

    private async Task<HttpResponseMessage> SendUploadRequestAsync(
        HttpRequestMessage request,
        string url,
        long? packageBytes,
        string correlationId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            if (cancellationToken.IsCancellationRequested) throw;
            throw new CliHttpRequestException(
                BuildUploadDiagnostic(_http.BaseAddress, url, packageBytes, correlationId, ex),
                correlationId, ex);
        }
    }

    private async Task<JsonElement> WaitForDeploymentResultAsync(
        string appId,
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        await EnsureSuccessAsync(response);
        var accepted = await ReadJsonAsync(response, cancellationToken);
        var operationId = GetDeploymentOperationId(accepted);
        while (true)
        {
            using var statusResponse = await _http.GetAsync($"api/apps/{appId}/deploy-operations/{operationId}", cancellationToken);
            await EnsureSuccessAsync(statusResponse);
            var status = await ReadJsonAsync(statusResponse, cancellationToken);
            if (IsTerminalDeploymentStatus(status)) return GetDeploymentResult(status);
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }
    }

    private static Guid GetDeploymentOperationId(JsonElement accepted)
        => accepted.TryGetProperty("operationId", out var operationIdProperty)
            && Guid.TryParse(operationIdProperty.GetString(), out var operationId)
                ? operationId
                : throw new InvalidOperationException("Deploy package response did not contain an operation ID.");

    private static bool IsTerminalDeploymentStatus(JsonElement status)
    {
        var value = GetStringProperty(status, "status");
        return string.Equals(value, "Succeeded", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "Failed", StringComparison.OrdinalIgnoreCase);
    }

    private static JsonElement GetDeploymentResult(JsonElement status)
        => status.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
            ? result.Clone()
            : status;

    private static long? GetPackageBytes(Stream stream)
    {
        try
        {
            return stream.CanSeek ? stream.Length - stream.Position : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static string BuildUploadDiagnostic(
        Uri? baseAddress,
        string url,
        long? packageBytes,
        string correlationId,
        Exception exception)
    {
        var requestUri = baseAddress is null
            ? new Uri(url, UriKind.RelativeOrAbsolute)
            : new Uri(baseAddress, url);
        var category = exception switch
        {
            TaskCanceledException => "Timeout",
            _ when ContainsException<AuthenticationException>(exception)
                => "SecureConnectionError",
            _ when ContainsException<SocketException>(exception)
                || ContainsException<IOException>(exception) => "ConnectionError",
            _ => "ConnectionError"
        };
        var bytes = packageBytes.HasValue ? packageBytes.Value.ToString() : "unknown";
        var chain = string.Join(" -> ", ExceptionChain(exception));

        return $"Phase: deploy-package HTTP upload; "
            + $"Request host/path: {requestUri.Host}{requestUri.AbsolutePath}{requestUri.Query}; "
            + $"Package bytes: {bytes}; "
            + $"HTTP request error category: {category}; "
            + $"Exception chain: {chain}; "
            + $"Correlation ID: {correlationId}"
            + (category == "ConnectionError"
                ? ". The server may have rejected the package before reading it; run with --verbose or check the API log for this correlation ID"
                : "");
    }

    private static IEnumerable<string> ExceptionChain(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            yield return current is SocketException socket
                ? $"{current.GetType().Name} {socket.SocketErrorCode}"
                : current.GetType().Name;
        }
    }

    private static bool ContainsException<TException>(Exception exception)
        where TException : Exception
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is TException)
            {
                return true;
            }
        }

        return false;
    }

    public async Task<JsonElement> GetManagedRuntimeReadinessAsync(string appId, CancellationToken ct = default)
    {
        using var resp = await PostJsonAsync($"api/apps/{appId}/managed-runtime/readiness", "{}", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    // ── Publish app / versioning ──────────────────────────────────────────────

    public async Task PublishAppAsync(
        string appId,
        string publicUrl,
        bool requiresAuthentication = false,
        string? category = null,
        string? tags = null,
        bool isForkable = false,
        CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new
        {
            publicUrl,
            requiresAuthentication,
            category,
            tags,
            isForkable
        }, JsonOptions);
        using var resp = await PostJsonAsync($"api/apps/{appId}/publish", payload, ct);
        await EnsureSuccessAsync(resp);
    }

    public async Task<JsonElement> CreateVersionSnapshotAsync(
        string appId,
        string? trigger = null,
        string? summary = null,
        string? source = null,
        string? reason = null,
        CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { summary, trigger = trigger ?? "ManualSave", source, reason }, JsonOptions);
        using var resp = await PostJsonAsync($"api/apps/{appId}/versions/snapshot", payload, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    // ── Catalog sources (system administrator) ───────────────────────────────

    public async Task<JsonElement> ListCatalogSourcesAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("api/admin/catalog/sources", ct);
        await EnsureCatalogSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    /// <summary>Adds a source, or with dryRun only checks it and reports what would be added. The token goes in the body, never in a URL.</summary>
    public async Task<JsonElement> AddCatalogSourceAsync(string repo, string? branch, string? name, string? token, bool dryRun, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { repo, branch, name, token }, JsonOptions);
        using var resp = await PostJsonAsync("api/admin/catalog/sources" + (dryRun ? "?dryRun=true" : ""), payload, ct);
        await EnsureCatalogSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> SetCatalogSourceEnabledAsync(string id, bool enabled, CancellationToken ct = default)
    {
        var content = new StringContent(JsonSerializer.Serialize(new { enabled }, JsonOptions), Encoding.UTF8, "application/json");
        using var resp = await _http.PutAsync($"api/admin/catalog/sources/{Uri.EscapeDataString(id)}/enabled", content, ct);
        await EnsureCatalogSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task RemoveCatalogSourceAsync(string id, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"api/admin/catalog/sources/{Uri.EscapeDataString(id)}", ct);
        await EnsureCatalogSuccessAsync(resp);
    }

    /// <summary>Turns the answer into a message a person can act on: the server's reason, or who may do this.</summary>
    private static async Task EnsureCatalogSuccessAsync(HttpResponseMessage resp)
    {
        if (resp.IsSuccessStatusCode) return;
        var body = await resp.Content.ReadAsStringAsync();
        string? reason = null;
        try { reason = JsonDocument.Parse(body).RootElement.GetProperty("message").GetString(); } catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
        throw new InvalidOperationException(resp.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "The server did not accept this login. Run automaton login again.",
            HttpStatusCode.Forbidden => "Only a system administrator can manage catalog sources, with a key made by automaton login (a read-only or runner key is refused).",
            HttpStatusCode.NotFound when reason is null => "No catalog source with that id. Run automaton catalog sources list.",
            _ => reason ?? $"The server answered {(int)resp.StatusCode}."
        });
    }

    // ── Catalog (installing apps) ─────────────────────────────────────────────

    /// <summary>One page of the catalog as the signed-in user sees it.</summary>
    public async Task<JsonElement> GetCatalogPageAsync(string? search, string? category, string? source, bool installed, int page, CancellationToken ct = default, bool refresh = false)
    {
        var query = new List<string> { $"page={page}", "pageSize=100" };
        if (!string.IsNullOrWhiteSpace(search)) query.Add("q=" + Uri.EscapeDataString(search));
        if (!string.IsNullOrWhiteSpace(category)) query.Add("category=" + Uri.EscapeDataString(category));
        if (!string.IsNullOrWhiteSpace(source)) query.Add("source=" + Uri.EscapeDataString(source));
        if (installed) query.Add("installed=true");
        if (refresh) query.Add("refresh=true");
        using var resp = await _http.GetAsync("api/catalog?" + string.Join('&', query), ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    /// <summary>The pinned source of a catalog entry with its settings, secrets and permissions, before anything is created. With an app, the server reads that app's private repository with its saved token.</summary>
    public async Task<JsonElement> GetCatalogInstallSourceAsync(string repo, string folder, string commit, string? appId, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync(
            $"api/catalog/install-source?repo={Uri.EscapeDataString(repo)}&commit={Uri.EscapeDataString(commit)}&folder={Uri.EscapeDataString(folder)}{(appId is null ? "" : "&appId=" + Uri.EscapeDataString(appId))}", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> InstallFromGitAsync(string repo, string folder, string branch, string? name, string? runnerId, string? tokenSecret, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { repo, folder, commit = "", branch, name, runnerId, tokenSecret }, JsonOptions);
        using var resp = await PostJsonAsync("api/catalog/install", payload, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> InstallCatalogAppAsync(string repo, string folder, string commit, string? name, string? runnerId, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { repo, folder, commit, name, runnerId }, JsonOptions);
        using var resp = await PostJsonAsync("api/catalog/install", payload, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    /// <summary>Deploys the app's stored source to its default target; returns the operation id, and with wait the finished result.</summary>
    public async Task<JsonElement> DeployStoredSourceAsync(string appId, bool wait, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsync($"api/apps/{appId}/deploy", null, ct);
        if (wait) return await WaitForDeploymentResultAsync(appId, resp, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    /// <summary>Whether the catalog pins a newer commit than the app was installed from, and what would change.</summary>
    public async Task<JsonElement> GetCatalogUpdateAsync(string appId, CancellationToken ct = default, bool refresh = false)
    {
        using var resp = await _http.GetAsync($"api/catalog/apps/{Uri.EscapeDataString(appId)}/update" + (refresh ? "?refresh=true" : ""), ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    /// <summary>Replaces the app's files with the catalog's newer commit and redeploys; with wait, returns the finished result.</summary>
    public async Task<JsonElement> UpdateCatalogAppAsync(string appId, string commit, bool confirmEdited, bool wait, CancellationToken ct = default)
    {
        using var resp = await PostJsonAsync($"api/catalog/apps/{Uri.EscapeDataString(appId)}/update", JsonSerializer.Serialize(new { commit, confirmEdited, createSchedules = false }, JsonOptions), ct);
        if (wait) return await WaitForDeploymentResultAsync(appId, resp, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> ConnectGitAsync(string appId, string repo, string? folder, string? branch, string? tokenSecret, bool confirmReplace, bool wait, CancellationToken ct = default)
    {
        using var resp = await PostJsonAsync($"api/catalog/apps/{Uri.EscapeDataString(appId)}/connect", JsonSerializer.Serialize(new { repo, folder, branch, tokenSecret, confirmReplace }, JsonOptions), ct);
        if (wait) return await WaitForDeploymentResultAsync(appId, resp, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<List<JsonElement>> ListActionSchedulesAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("api/action-schedules", ct);
        await EnsureSuccessAsync(resp);
        var list = await ReadJsonAsync(resp, ct);
        return list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().Select(item => item.Clone()).ToList() : [];
    }

    public async Task<JsonElement> CreateActionScheduleAsync(object schedule, CancellationToken ct = default)
    {
        using var resp = await PostJsonAsync("api/action-schedules", JsonSerializer.Serialize(schedule, JsonOptions), ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> UpdateActionScheduleAsync(Guid id, object schedule, CancellationToken ct = default)
    {
        using var resp = await _http.PutAsync($"api/action-schedules/{id}",
            new StringContent(JsonSerializer.Serialize(schedule, JsonOptions), System.Text.Encoding.UTF8, "application/json"), ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> SetActionScheduleEnabledAsync(Guid id, bool enabled, CancellationToken ct = default)
    {
        using var resp = await PostJsonAsync($"api/action-schedules/{id}/{(enabled ? "enable" : "disable")}", "{}", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task DeleteActionScheduleAsync(Guid id, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"api/action-schedules/{id}", ct);
        await EnsureSuccessAsync(resp);
    }

    // ── Projects ──────────────────────────────────────────────────────────────

    public async Task<JsonElement> ListProjectsAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("api/projects", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> CreateProjectAsync(string name, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { name, displayName = name }, JsonOptions);
        using var resp = await PostJsonAsync("api/projects", payload, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task AddAppToProjectAsync(string projectId, string appId, CancellationToken ct = default)
    {
        using var resp = await PostJsonAsync($"api/projects/{Uri.EscapeDataString(projectId)}/apps/{Uri.EscapeDataString(appId)}", "{}", ct);
        await EnsureSuccessAsync(resp);
    }

    public async Task RemoveAppFromProjectAsync(string projectId, string appId, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"api/projects/{Uri.EscapeDataString(projectId)}/apps/{Uri.EscapeDataString(appId)}", ct);
        await EnsureSuccessAsync(resp);
    }

    public async Task<JsonElement> ListProjectRunnersAsync(string projectId, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"api/projects/{Uri.EscapeDataString(projectId)}/runners", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task AddRunnerToProjectAsync(string projectId, string runnerId, CancellationToken ct = default)
    {
        using var resp = await PostJsonAsync($"api/projects/{Uri.EscapeDataString(projectId)}/runners/{Uri.EscapeDataString(runnerId)}", "{}", ct);
        await EnsureSuccessAsync(resp);
    }

    public async Task RemoveRunnerFromProjectAsync(string projectId, string runnerId, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"api/projects/{Uri.EscapeDataString(projectId)}/runners/{Uri.EscapeDataString(runnerId)}", ct);
        await EnsureSuccessAsync(resp);
    }

    // ── Runners ───────────────────────────────────────────────────────────────

    public async Task<JsonElement> CreateRunnerInstallationAsync(string name, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { runnerName = name, applicationProfile = Automaton.Core.Enums.RunnerApplicationProfiles.MachineManagement, acknowledgeHostAccess = true }, JsonOptions);
        using var resp = await PostJsonAsync("api/self-hosted-runners/installations", payload, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> GetRunnerInstallationStatusAsync(string installationId, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"api/self-hosted-runners/installations/{Uri.EscapeDataString(installationId)}/status", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public Task<JsonElement> ListRunnersAsync(CancellationToken ct = default)
        => ListRunnersAsync(projectId: null, ct);

    // Without a project ID the server lists personal Runners; with one, the project's Runners.
    public async Task<JsonElement> ListRunnersAsync(string? projectId, CancellationToken ct = default)
    {
        var path = string.IsNullOrWhiteSpace(projectId)
            ? "api/runners"
            : $"api/runners?projectId={Uri.EscapeDataString(projectId)}";
        using var resp = await _http.GetAsync(path, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> PrepareRunnerRemovalAsync(string runnerId, CancellationToken ct = default)
    {
        using var resp = await PostJsonAsync($"api/runners/{Uri.EscapeDataString(runnerId)}/removal", "{}", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    /// <summary>Starts a one-click upgrade of an online Runner to the server's configured image.</summary>
    public async Task<JsonElement> StartRunnerUpgradeAsync(string runnerId, CancellationToken ct = default)
    {
        using var resp = await PostJsonAsync($"api/runners/{Uri.EscapeDataString(runnerId)}/upgrade", "{}", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<JsonElement> GetRunnerUpgradeAsync(string runnerId, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"api/runners/{Uri.EscapeDataString(runnerId)}/upgrade", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    /// <summary>Administrator: deletes an offline Runner and its apps without host cleanup; returns what was skipped.</summary>
    public async Task<IReadOnlyList<string>> DeleteOfflineRunnerAsync(string runnerId, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"api/runners/{Uri.EscapeDataString(runnerId)}?abandonOffline=true", ct);
        await EnsureSuccessAsync(resp);
        return await ReadSkippedHostCleanupAsync(resp, ct);
    }

    public async Task DeleteRunnerAsync(string runnerId, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"api/runners/{Uri.EscapeDataString(runnerId)}?hostCleanupConfirmed=true", ct);
        await EnsureSuccessAsync(resp);
    }

    // ── Marketplace listing ───────────────────────────────────────────────────

    // Fields left out of the payload are not changed.
    public async Task UpdateListingAsync(string appId, object listing, CancellationToken ct = default)
    {
        using var content = new StringContent(JsonSerializer.Serialize(listing, JsonOptions), Encoding.UTF8, "application/json");
        using var resp = await _http.PutAsync($"api/apps/{appId}/listing", content, ct);
        await EnsureSuccessAsync(resp);
    }

    public Task<JsonElement> UploadListingCoverAsync(
        string appId, Stream image, string fileName, string contentType, CancellationToken ct = default)
        => UploadImageAsync($"api/apps/{appId}/upload-background", image, fileName, contentType, ct);

    public Task<JsonElement> UploadListingScreenshotAsync(
        string appId, Stream image, string fileName, string contentType, CancellationToken ct = default)
        => UploadImageAsync($"api/apps/{appId}/screenshots", image, fileName, contentType, ct);

    public async Task DeleteListingScreenshotAsync(string appId, string screenshotId, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync(
            $"api/apps/{appId}/screenshots/{Uri.EscapeDataString(screenshotId)}", ct);
        await EnsureSuccessAsync(resp);
    }

    private async Task<JsonElement> UploadImageAsync(
        string url, Stream image, string fileName, string contentType, CancellationToken ct)
    {
        using var content = new MultipartFormDataContent();
        var file = new StreamContent(image);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        content.Add(file, "file", fileName);
        using var resp = await _http.PostAsync(url, content, ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    // ── App files ─────────────────────────────────────────────────────────────

    public async Task<JsonElement> ListScopedFilesAsync(string appId, string scope, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"api/apps/{appId}/filesystem?scope={Uri.EscapeDataString(scope)}", ct);
        await EnsureSuccessAsync(resp);
        return await ReadJsonAsync(resp, ct);
    }

    public async Task<string> ReadScopedFileAsync(string appId, string scope, string path, CancellationToken ct = default)
    {
        var encodedScope = Uri.EscapeDataString(scope);
        var encodedPath = EncodeCatchAllPath(path);
        using var resp = await _http.GetAsync($"api/apps/{appId}/filesystem/{encodedScope}/{encodedPath}", ct);
        await EnsureSuccessAsync(resp);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return UnwrapFileContent(body);
    }

    internal static string EncodeCatchAllPath(string path)
    {
        var normalized = path.Replace('\\', '/');
        return string.Join('/', normalized.Split('/', StringSplitOptions.None).Select(Uri.EscapeDataString));
    }

    public async Task<IReadOnlyList<GuidanceSource>> GetAiGuidanceExportAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("api/ai-guidance/export", ct);
        await EnsureSuccessAsync(resp);
        var json = await ReadJsonAsync(resp, ct);
        var files = new List<GuidanceSource>();

        if (json.TryGetProperty("files", out var filesProperty) && filesProperty.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in filesProperty.EnumerateArray())
            {
                var outputPath = item.TryGetProperty("outputPath", out var outputPathProperty)
                    ? outputPathProperty.GetString()
                    : null;
                var content = item.TryGetProperty("content", out var contentProperty)
                    ? contentProperty.GetString()
                    : null;

                if (!string.IsNullOrWhiteSpace(outputPath) && content is not null)
                {
                    files.Add(new GuidanceSource(outputPath, content));
                }
            }
        }

        return files;
    }

    private static string UnwrapFileContent(string body)
    {
        const int maxEnvelopeDepth = 5;
        var current = body;

        for (var depth = 0; depth < maxEnvelopeDepth; depth++)
        {
            try
            {
                using var doc = JsonDocument.Parse(current);
                var root = doc.RootElement;

                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("success", out var successProperty)
                    || (successProperty.ValueKind != JsonValueKind.True && successProperty.ValueKind != JsonValueKind.False)
                    || !root.TryGetProperty("content", out var contentProperty)
                    || contentProperty.ValueKind != JsonValueKind.String)
                {
                    return current;
                }

                current = contentProperty.GetString() ?? string.Empty;
            }
            catch (JsonException)
            {
                // Raw file bodies are not JSON and should be returned unchanged.
                return current;
            }
        }

        return current;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private async Task<HttpResponseMessage> PostJsonAsync(string url, string json, CancellationToken ct)
    {
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await _http.PostAsync(url, content, ct);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        var body = await resp.Content.ReadAsStringAsync(ct);

        try
        {
            return JsonDocument.Parse(body).RootElement.Clone();
        }
        catch (JsonException ex)
        {
            var mediaType = resp.Content.Headers.ContentType?.MediaType;
            var preview = body.Length > 160 ? body[..160] + "..." : body;
            var looksLikeHtml = preview.TrimStart().StartsWith("<", StringComparison.Ordinal);
            var formatHint = looksLikeHtml || string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase)
                ? "The server returned HTML instead of the Automaton API JSON response. Verify you are using the API base URL, for example https://api.automaton.monster."
                : "The server returned a non-JSON response.";

            throw new InvalidOperationException(
                $"Unexpected response from {resp.RequestMessage?.RequestUri}. {formatHint} Content-Type: {mediaType ?? "unknown"}. Response preview: {preview}",
                ex);
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage resp)
    {
        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync();
            var reason = ServerReason(body);
            if (resp.StatusCode == System.Net.HttpStatusCode.TooManyRequests && RetryHint(resp.Headers.RetryAfter) is { } hint
                && reason?.Contains("try again in", StringComparison.OrdinalIgnoreCase) != true)
                reason = $"{(reason ?? "Too many requests.").Replace(" Please try again later.", "", StringComparison.OrdinalIgnoreCase)} {hint}";
            throw new HttpRequestException(
                reason ?? $"API error {(int)resp.StatusCode} {resp.ReasonPhrase}: {body}",
                null, resp.StatusCode);
        }
    }

    internal static string? RetryHint(System.Net.Http.Headers.RetryConditionHeaderValue? retryAfter)
    {
        if ((retryAfter?.Delta ?? retryAfter?.Date - DateTimeOffset.UtcNow) is not { } wait || wait <= TimeSpan.Zero) return null;
        var (count, unit) = wait <= TimeSpan.FromSeconds(90)
            ? ((int)Math.Ceiling(wait.TotalSeconds), "second")
            : ((int)Math.Ceiling(wait.TotalMinutes), "minute");
        return $"Try again in {count} {unit}{(count == 1 ? "" : "s")}.";
    }

    /// <summary>The server's own reason from a problem or error body (detail, message, error, errors, then title), or null.</summary>
    internal static string? ServerReason(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var name in new[] { "detail", "message", "error" })
                if (doc.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(value.GetString()))
                    return value.GetString();
            if (doc.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
            {
                var messages = errors.EnumerateObject()
                    .SelectMany(p => p.Value.ValueKind == JsonValueKind.Array ? p.Value.EnumerateArray() : Enumerable.Empty<JsonElement>())
                    .Where(v => v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()))
                    .Select(v => v.GetString()!)
                    .ToList();
                if (messages.Count > 0) return string.Join(" ", messages);
            }
            if (doc.RootElement.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(title.GetString()))
                return title.GetString();
        }
        catch (JsonException) { }
        return null;
    }

    public void Dispose() => _http.Dispose();
}

public sealed class CliHttpRequestException : HttpRequestException
{
    public CliHttpRequestException(string message, string correlationId, Exception innerException)
        : base(message, innerException) => CorrelationId = correlationId;

    public string CorrelationId { get; }
}

public sealed record CliAuthorizationResponse(
    Guid RequestId,
    string UserCode,
    string Verifier,
    string VerificationUrl,
    int ExpiresIn,
    int PollInterval);
