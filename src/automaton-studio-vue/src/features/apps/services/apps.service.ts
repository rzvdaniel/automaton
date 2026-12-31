/**
 * Apps service for API calls
 * Connects to ASP.NET backend apps endpoints
 */
import apiClient from '@/shared/services/api/axios-instance'
import { APP_ACTION_TIMEOUT_MS, DROPPED_CALL_POLLS, DROPPED_CALL_POLL_MS, isConnectionDropped } from '../utils/app-action-error'
import type {
  AppFileListing,
  InstallSource,
  CatalogQuery,
  CatalogResponse,
  CatalogSource,
  CatalogSourceInput,
  GitAppSource,
  DeploymentOperation,
  AppPermissionsResponse,
  AppSecretSummary,
  AppSettingValue,
  SecretAuditEntry,
  AppDeploymentTarget,
  App,
  AppListItem,
  AppTagSettings,
  AppScreenshot,
  PublishAppRequest,
  AppCustomDomains,
  AppSharing,
  AppPauseState,
  AppDiskUsage,
  AppOutput,
  MyTeam,
  SharingAudience,
  ExportAppResponse,
  FileNode,
  ApplicationContract,
} from '../types/apps.types'
import { getFileIcon } from '../types/apps.types'

/** One file the owner changed against the installed catalog version; diff is null for binary or very large files. */
export type CatalogEditedFile = { path: string; status: 'changed' | 'added' | 'removed'; binary: boolean; diff: string | null }

export type CatalogUpdate = {
  available: boolean
  installedCommit: string | null
  latestCommit: string | null
  compareUrl: string | null
  edited: boolean
  newSecrets: string[]
  newSettings: string[]
  newPermissions: string[]
  deployFailed?: boolean
  deployError?: string | null
  runningCommit?: string | null
  hasPreviousVersion?: boolean
  editedFiles?: CatalogEditedFile[]
  /** The owner's files already equal the new catalog version: a normal update, nothing is lost. */
  editsMatchLatest?: boolean
  /** The owner chose Keep my version: no update is offered until they resume. */
  paused?: boolean
  /** Whether the newest version could be read; null when the app has no source to check. */
  checked?: boolean | null
}

export type DeployAppResult = {
  success: boolean
  message?: string
  state?: string
  requiresRetry?: boolean
  actions?: Array<{ key: string; status: string; deploymentHash?: string; message?: string }>
}

export type AppActionExecution = {
  id: string
  appId: string
  moduleKey: string
  triggerType?: string
  triggerName?: string
  status: string
  exitCode?: number
  errorCode?: string
  failureSummary?: string
  createdAtUtc: string
  startedAtUtc?: string
  completedAtUtc?: string
}

/** A saved version of an app's source (a restore point). */
export type AppSavedVersion = {
  id: string
  versionNumber: number
  summary: string
  reason?: string | null
  createdAt: string
  restorable: boolean
}

export type AppActionVersion = {
  version: string
  contentHash?: string
  createdAtUtc: string
  sizeBytes: number
  isCurrent: boolean
}

class AppsService {
  private sortFileNodes(nodes: FileNode[]): FileNode[] {
    return [...nodes]
      .map((node) => ({
        ...node,
        children: node.children ? this.sortFileNodes(node.children) : node.children,
      }))
      .sort((a, b) => {
        if (a.type !== b.type) {
          return a.type === 'folder' ? -1 : 1
        }

        return a.name.localeCompare(b.name, undefined, {
          sensitivity: 'base',
          numeric: true,
        })
      })
  }

  private sanitizeArchiveFileName(name: string | undefined, extension: string): string {
    const fallbackBaseName = 'app-export'
    const baseName = (name || '')
      // eslint-disable-next-line no-control-regex
      .replace(/[<>:"/\\|?*\x00-\x1F]/g, '-')
      .trim()

    const finalBaseName = baseName || fallbackBaseName
    return finalBaseName.toLowerCase().endsWith(extension.toLowerCase())
      ? finalBaseName
      : `${finalBaseName}${extension}`
  }

  private getDownloadFileName(
    contentDisposition: string | undefined,
    fallbackName: string | undefined,
    extension: string,
  ): string {
    if (contentDisposition) {
      const utf8Match = contentDisposition.match(/filename\*\s*=\s*UTF-8''([^;]+)/i)
      if (utf8Match?.[1]) {
        return decodeURIComponent(utf8Match[1].trim().replace(/^"(.*)"$/, '$1'))
      }

      const asciiMatch = contentDisposition.match(/filename\s*=\s*("?)([^";]+)\1/i)
      if (asciiMatch?.[2]) {
        return asciiMatch[2].trim()
      }
    }

    return this.sanitizeArchiveFileName(fallbackName, extension)
  }

  /**
   * Get tag suggestions for the active personal or project context.
   */
  async getTagSuggestions(projectId?: string): Promise<string[]> {
    const params = projectId ? { projectId } : {}
    const { data } = await apiClient.get<string[]>('/api/apps/tags', { params })
    return data
  }

  async listSecretHistory(appId: string): Promise<SecretAuditEntry[]> {
    const { data } = await apiClient.get<SecretAuditEntry[]>(`/api/apps/${appId}/secrets/history`)
    return data
  }

  async getPermissions(appId: string): Promise<AppPermissionsResponse> {
    const { data } = await apiClient.get<AppPermissionsResponse>(`/api/apps/${appId}/permissions`)
    return data
  }

  async listSecrets(appId: string): Promise<AppSecretSummary[]> {
    const { data } = await apiClient.get<AppSecretSummary[]>(`/api/apps/${appId}/secrets`)
    return data
  }

  /** Values saved as settings, which can be shown again. Declared secrets never appear. */
  async listSettingValues(appId: string): Promise<AppSettingValue[]> {
    const { data } = await apiClient.get<AppSettingValue[]>(`/api/apps/${appId}/setting-values`)
    return data
  }

  async setSettingValue(appId: string, name: string, value: string): Promise<void> {
    await apiClient.put(`/api/apps/${appId}/setting-values/${encodeURIComponent(name)}`, { value })
  }

  /** Back to the declared default; also removes an older override stored as a secret. */
  async deleteSettingValue(appId: string, name: string): Promise<void> {
    await apiClient.delete(`/api/apps/${appId}/setting-values/${encodeURIComponent(name)}`)
  }

  async setSecret(appId: string, name: string, value: string): Promise<void> {
    await apiClient.put(`/api/apps/${appId}/secrets/${encodeURIComponent(name)}`, { value })
  }

  async deleteSecret(appId: string, name: string): Promise<void> {
    await apiClient.delete(`/api/apps/${appId}/secrets/${encodeURIComponent(name)}`)
  }

  async getTagSettings(id: string): Promise<AppTagSettings> {
    const { data } = await apiClient.get<AppTagSettings>(`/api/apps/${id}/tag-settings`)
    return data
  }

  async updateTagSettings(id: string, tags: string[]): Promise<void> {
    await apiClient.put(`/api/apps/${id}/tag-settings`, { tags })
  }

  /**
   * Get all apps for the current user
   * GET /api/apps
   */
  async list(projectId?: string): Promise<App[]> {
    const params = projectId ? { projectId } : {}
    const { data } = await apiClient.get<App[]>('/api/apps', { params })
    return data
  }

  async getApps(projectId?: string): Promise<AppListItem[]> {
    const params = projectId ? { projectId } : {}
    const { data } = await apiClient.get<AppListItem[]>('/api/apps', { params })
    return data
  }

  /**
   * Get a single app by ID
   * GET /api/apps/{id}
   */
  async get(id: string): Promise<App> {
    const { data } = await apiClient.get<App>(`/api/apps/${id}`)
    return data
  }

  /**
   * Export an app as a portable zip archive.
   * GET /api/apps/{id}/export
   */
  async exportApp(id: string, fallbackAppName?: string): Promise<ExportAppResponse> {
    const response = await apiClient.get<Blob>(`/api/apps/${id}/export`, {
      responseType: 'blob',
    })

    const contentDisposition = response.headers['content-disposition'] as string | undefined
    const fileName = this.getDownloadFileName(contentDisposition, fallbackAppName, '.zip')

    return {
      blob: response.data,
      fileName,
    }
  }

  /** GET /api/apps/{id}/files/available: whether this person may look at the app's data folder. */
  async filesAvailable(id: string): Promise<boolean> {
    try {
      await apiClient.get(`/api/apps/${id}/files/available`)
      return true
    } catch {
      return false
    }
  }

  /** GET /api/apps/{id}/files?path= */
  async listFiles(id: string, path: string): Promise<AppFileListing> {
    const { data } = await apiClient.get<AppFileListing>(`/api/apps/${id}/files`, { params: { path } })
    return data
  }

  /** GET /api/apps/{id}/files/content?view=true: the file as text, at most 1 MB. */
  async viewFile(id: string, path: string): Promise<string> {
    const { data } = await apiClient.get<string>(`/api/apps/${id}/files/content`, { params: { path, view: true }, responseType: 'text', transformResponse: (body) => body })
    return data
  }

  /** GET /api/apps/{id}/files/content: the file as a download. */
  async downloadFile(id: string, path: string): Promise<Blob> {
    const { data } = await apiClient.get<Blob>(`/api/apps/${id}/files/content`, { params: { path }, responseType: 'blob' })
    return data
  }

  /**
   * Update an existing app
   * PUT /api/apps/{id}
   */
  async update(id: string, app: Partial<App>): Promise<void> {
    await apiClient.put(`/api/apps/${id}`, app)
  }

  /**
   * Delete an app
   * DELETE /api/apps/{id}
   */
  async delete(id: string): Promise<void> {
    await apiClient.delete(`/api/apps/${id}`)
  }

  /**
   * Administrator: delete an app whose Runner is offline for good, skipping cleanup on that machine.
   * DELETE /api/apps/{id}?abandonOfflineRuntimes=true
   */
  async deleteAbandoningOfflineRuntimes(id: string): Promise<string[]> {
    const { data } = await apiClient.delete<{ skippedHostCleanup: string[] }>(`/api/apps/${id}`, {
      params: { abandonOfflineRuntimes: true },
    })
    return data.skippedHostCleanup
  }

  /**
   * Pause (stop, schedules off, paused page) or resume an app. POST /api/apps/{id}/pause and /resume
   * A browser can drop a long request (Chromium aborts every request in flight when the machine's network interfaces change,
   * which a container start can trigger) while the server carries on; then Studio reads the app until it shows the new state.
   */
  async setPaused(id: string, paused: boolean, reason?: string): Promise<AppPauseState> {
    try {
      const body = paused && reason?.trim() ? { reason: reason.trim() } : undefined
      return (await apiClient.post<AppPauseState>(`/api/apps/${id}/${paused ? 'pause' : 'resume'}`, body, { timeout: APP_ACTION_TIMEOUT_MS })).data
    } catch (failure) {
      if (!isConnectionDropped(failure)) throw failure
      for (let attempt = 0; attempt < DROPPED_CALL_POLLS; attempt++) {
        await new Promise((resolve) => setTimeout(resolve, DROPPED_CALL_POLL_MS))
        const app = await this.get(id).catch(() => null)
        if (app && !!app.isPaused === paused) return { appId: id, paused, schedulesChanged: 0, warnings: [] }
      }
      throw failure
    }
  }

  /**
   * Restart the running app so it loads changed settings and secrets. POST /api/apps/{id}/restart; 409 while paused.
   * `confirmed` is false when the connection dropped before the answer: the server carries on with the restart.
   */
  async restart(id: string): Promise<{ restarted: number, confirmed: boolean }> {
    try {
      const { data } = await apiClient.post<{ restarted: number }>(`/api/apps/${id}/restart`, undefined, { timeout: APP_ACTION_TIMEOUT_MS })
      return { restarted: data.restarted, confirmed: true }
    } catch (failure) {
      if (!isConnectionDropped(failure)) throw failure
      return { restarted: 1, confirmed: false }
    }
  }

  /** Disk the app uses, or null until a Runner has measured it. GET /api/apps/{id}/disk (204 while unmeasured). */
  async getDisk(id: string): Promise<AppDiskUsage | null> {
    const response = await apiClient.get<AppDiskUsage | ''>(`/api/apps/${id}/disk`)
    return response.status === 204 || !response.data ? null : response.data
  }

  /** GET /api/apps/{id}/output */
  async getOutput(id: string): Promise<AppOutput> {
    return (await apiClient.get<AppOutput>(`/api/apps/${id}/output`)).data
  }

  /** The app's own domains. GET /api/apps/{id}/domains */
  async getCustomDomains(id: string): Promise<AppCustomDomains> {
    return (await apiClient.get<AppCustomDomains>(`/api/apps/${id}/domains`)).data
  }

  async addCustomDomain(id: string, host: string): Promise<AppCustomDomains> {
    return (await apiClient.post<AppCustomDomains>(`/api/apps/${id}/domains`, { host })).data
  }

  /** Checks the domain's DNS; it routes once it points at this server. */
  async verifyCustomDomain(id: string, domainId: string): Promise<AppCustomDomains> {
    return (await apiClient.post<AppCustomDomains>(`/api/apps/${id}/domains/${domainId}/verify`)).data
  }

  async setPrimaryCustomDomain(id: string, domainId: string): Promise<AppCustomDomains> {
    return (await apiClient.put<AppCustomDomains>(`/api/apps/${id}/domains/${domainId}/primary`)).data
  }

  async removeCustomDomain(id: string, domainId: string): Promise<AppCustomDomains> {
    return (await apiClient.delete<AppCustomDomains>(`/api/apps/${id}/domains/${domainId}`)).data
  }

  /** Who can open the app. GET /api/apps/{id}/sharing */
  async getSharing(id: string): Promise<AppSharing> {
    return (await apiClient.get<AppSharing>(`/api/apps/${id}/sharing`)).data
  }

  async setSharing(
    id: string,
    audience: SharingAudience,
    publicUrl?: string,
    teamId?: string,
    listed?: boolean,
  ): Promise<AppSharing> {
    return (await apiClient.put<AppSharing>(`/api/apps/${id}/sharing`, { audience, publicUrl, teamId, listed })).data
  }

  /** The teams the signed-in person can share an app with. GET /api/projects */
  async listMyTeams(): Promise<MyTeam[]> {
    return (await apiClient.get<MyTeam[]>('/api/projects')).data ?? []
  }

  /** How the app appears in the store. PUT /api/apps/{id}/listing; an empty category clears it. */
  async updateListing(id: string, listing: { summary: string, category: string, tags: string[] }): Promise<void> {
    await apiClient.put(`/api/apps/${id}/listing`, listing)
  }

  async addSharedPerson(id: string, email: string): Promise<AppSharing> {
    return (await apiClient.post<AppSharing>(`/api/apps/${id}/sharing/people`, { email })).data
  }

  async removeSharedPerson(id: string, userId: string): Promise<AppSharing> {
    return (await apiClient.delete<AppSharing>(`/api/apps/${id}/sharing/people/${userId}`)).data
  }

  /**
   * Publish an app
   * POST /api/apps/{id}/publish
   */
  async publish(id: string, request: PublishAppRequest): Promise<void> {
    await apiClient.post(`/api/apps/${id}/publish`, request)
  }

  /**
   * Unpublish an app
   * POST /api/apps/{id}/unpublish
   */
  async unpublish(id: string): Promise<void> {
    await apiClient.post(`/api/apps/${id}/unpublish`)
  }

  /** What a published app needs from an installer: settings, secrets, permissions and default schedules. */
  async getInstallSource(sourceAppId: string): Promise<InstallSource> {
    const { data } = await apiClient.get<InstallSource>(`/api/apps/${sourceAppId}/fork-source`)
    return data
  }

  /** Installs a published app as a new app of the current user (a fork on the same server). */
  async install(sourceAppId: string, name: string, runnerId?: string): Promise<App> {
    const { data } = await apiClient.post<App>(`/api/apps/${sourceAppId}/fork`, { name, runnerId })
    return data
  }

  /** The catalog read by the server from the official automaton-apps repository (or its last good copy). */
  async getCatalog(refresh = false, query: CatalogQuery = {}): Promise<CatalogResponse> {
    const { data } = await apiClient.get<CatalogResponse>('/api/catalog', { params: { ...query, installed: query.installed || undefined, refresh: refresh || undefined } })
    return data
  }

  /** Catalog sources of this instance (system administrators only). The token of a private source is never returned. */
  async getCatalogSources(): Promise<CatalogSource[]> {
    const { data } = await apiClient.get<CatalogSource[]>('/api/admin/catalog/sources')
    return data
  }

  async addCatalogSource(input: CatalogSourceInput): Promise<CatalogSource> {
    const { data } = await apiClient.post<CatalogSource>('/api/admin/catalog/sources', input)
    return data
  }

  async setCatalogSourceEnabled(id: string, enabled: boolean): Promise<CatalogSource> {
    const { data } = await apiClient.put<CatalogSource>(`/api/admin/catalog/sources/${id}/enabled`, { enabled })
    return data
  }

  async removeCatalogSource(id: string): Promise<void> {
    await apiClient.delete(`/api/admin/catalog/sources/${id}`)
  }

  /** Pins a pasted GitHub address to a commit. */
  async resolveGitUrl(url: string, tokenSecret?: string): Promise<GitAppSource> {
    const { data } = await apiClient.get<GitAppSource>('/api/catalog/resolve', { params: { url, tokenSecret } })
    return data
  }

  /** What an app at a pinned commit needs from an installer (read from its automaton.json). */
  async getGitInstallSource(source: GitAppSource): Promise<InstallSource> {
    const { data } = await apiClient.get<InstallSource & { repo: string; folder: string; commit: string }>('/api/catalog/install-source', {
      params: { repo: source.repo, folder: source.folder || undefined, commit: source.commit, tokenSecret: source.tokenSecret },
    })
    return { ...data, id: '', git: { repo: data.repo, folder: data.folder, commit: data.commit } }
  }

  /** Installs an app from a pinned Git source as a new app of the current user. */
  async installFromGit(source: GitAppSource, name: string, runnerId?: string): Promise<App> {
    const { data } = await apiClient.post<App>('/api/catalog/install', { ...source, name, runnerId })
    return data
  }

  /** Whether the catalog pins a newer commit than the one this app was installed from, and what would change. */
  async getCatalogUpdate(id: string, refresh = false): Promise<CatalogUpdate> {
    const { data } = await apiClient.get<CatalogUpdate>(`/api/catalog/apps/${id}/update`, { params: refresh ? { refresh } : undefined })
    return data
  }

  /** Replaces the app's files with the catalog's newer commit and redeploys it (data, settings, secrets and schedules stay). */
  async applyCatalogUpdate(id: string, confirmEdited: boolean, commit: string | null): Promise<DeploymentOperation> {
    const { data } = await apiClient.post<DeploymentOperation>(`/api/catalog/apps/${id}/update`, { confirmEdited, commit })
    return data
  }

  /** Saved versions of the app's source, newest first. */
  async listSavedVersions(id: string): Promise<AppSavedVersion[]> {
    const { data } = await apiClient.get<AppSavedVersion[]>(`/api/apps/${id}/versions`)
    return data
  }

  /** Puts a saved version's files back (the current ones are saved first) and redeploys; returns the pending operation. */
  async restoreSavedVersion(id: string, versionNumber: number): Promise<DeploymentOperation> {
    const { data } = await apiClient.post<DeploymentOperation>(`/api/apps/${id}/versions/${versionNumber}/restore`)
    return data
  }

  /** Keep my version (true: stop catalog updates for this app) or resume them (false). */
  async setCatalogUpdatesPaused(id: string, paused: boolean): Promise<void> {
    await apiClient.post(`/api/catalog/apps/${id}/update/pause`, { paused })
  }

  /** Deploys the app from the source the server stores for it; returns the pending operation. */
  async deployStoredSource(id: string, targetSlug?: string): Promise<DeploymentOperation> {
    const { data } = await apiClient.post<DeploymentOperation>(`/api/apps/${id}/deploy`, null, {
      params: targetSlug ? { targetSlug } : undefined,
    })
    return data
  }

  /** Cancels the app's active deployment; the target becomes Failed so it can be redeployed or deleted. */
  async cancelDeployment(id: string, targetSlug?: string): Promise<void> {
    await apiClient.post(`/api/apps/${id}/deploy/cancel`, null, { params: targetSlug ? { targetSlug } : undefined })
  }

  async getDeploymentOperation(id: string, operationId: string): Promise<DeploymentOperation> {
    const { data } = await apiClient.get<DeploymentOperation>(`/api/apps/${id}/deploy-operations/${operationId}`)
    return data
  }

  async listDeploymentTargets(id: string): Promise<AppDeploymentTarget[]> {
    const { data } = await apiClient.get<AppDeploymentTarget[]>(`/api/apps/${id}/targets`)
    return data
  }

  async createDeploymentTarget(
    id: string,
    request: { name: string; slug: string; runnerId?: string | null },
  ): Promise<AppDeploymentTarget> {
    const { data } = await apiClient.post<AppDeploymentTarget>(`/api/apps/${id}/targets`, request)
    return data
  }

  async updateDeploymentTarget(
    id: string,
    targetId: string,
    request: { name: string; slug: string },
  ): Promise<AppDeploymentTarget> {
    const { data } = await apiClient.patch<AppDeploymentTarget>(`/api/apps/${id}/targets/${targetId}`, request)
    return data
  }

  async assignDeploymentTargetRunner(
    id: string,
    targetId: string,
    runnerId: string | null,
    cleanupDeployedRuntime: boolean,
  ): Promise<AppDeploymentTarget> {
    const { data } = await apiClient.post<AppDeploymentTarget>(
      `/api/apps/${id}/targets/${targetId}/assign-runner`,
      { runnerId, cleanupDeployedRuntime },
    )
    return data
  }

  async makeDefaultDeploymentTarget(id: string, targetId: string): Promise<AppDeploymentTarget> {
    const { data } = await apiClient.post<AppDeploymentTarget>(
      `/api/apps/${id}/targets/${targetId}/make-default`,
      {},
    )
    return data
  }

  async deleteDeploymentTarget(id: string, targetId: string): Promise<void> {
    await apiClient.delete(`/api/apps/${id}/targets/${targetId}`)
  }

  async runAction(id: string, actionKey: string, input: unknown): Promise<AppActionExecution> {
    const { data } = await apiClient.post<AppActionExecution>(
      `/api/apps/${id}/actions/${encodeURIComponent(actionKey)}/executions`,
      { input },
    )
    return data
  }

  async getActionArtifact(id: string, executionId: string, kind: 'logs' | 'result') {
    const { data } = await apiClient.get<{ available: boolean; content?: string; message?: string }>(
      `/api/apps/${id}/action-executions/${executionId}/${kind}`,
    )
    return data
  }

  async cancelAction(id: string, executionId: string): Promise<boolean> {
    const { data } = await apiClient.post<{ cancelled: boolean }>(
      `/api/apps/${id}/action-executions/${executionId}/cancel`,
      {},
    )
    return data.cancelled
  }

  async getActionExecution(id: string, executionId: string): Promise<AppActionExecution> {
    const { data } = await apiClient.get<AppActionExecution>(`/api/apps/${id}/action-executions/${executionId}`)
    return data
  }

  async listActionExecutions(id: string): Promise<AppActionExecution[]> {
    const { data } = await apiClient.get<AppActionExecution[]>(`/api/apps/${id}/action-executions`)
    return data
  }

  async listActionVersions(id: string, actionKey: string): Promise<AppActionVersion[]> {
    const { data } = await apiClient.get<{ versions: AppActionVersion[] }>(`/api/apps/${id}/actions/${encodeURIComponent(actionKey)}/versions`)
    return data.versions
  }

  async rollbackAction(id: string, actionKey: string, version: string): Promise<void> {
    await apiClient.post(`/api/apps/${id}/actions/${encodeURIComponent(actionKey)}/rollback`, { version })
  }

  async deleteActionVersion(id: string, actionKey: string, version: string): Promise<void> {
    await apiClient.delete(`/api/apps/${id}/actions/${encodeURIComponent(actionKey)}/versions/${encodeURIComponent(version)}`)
  }

  /** False when the app's own headers forbid showing it inside Studio's frame. */
  async canBeFramed(id: string): Promise<boolean> {
    const { data } = await apiClient.get<{ canBeFramed: boolean }>(`/api/apps/${id}/embeddable`)
    return data.canBeFramed
  }

  async createRuntimeLaunch(id: string): Promise<{ runtimeToken: string; runtimeUrl: string }> {
    const { data } = await apiClient.post<{ runtimeToken: string; runtimeUrl: string }>(`/api/apps/${id}/runtime-launch`, {})
    return data
  }

  /**
   * Update the execution runner for an app
   * PUT /api/apps/{id}/runner
   */
  async updateRunner(id: string, runnerId: string | null): Promise<void> {
    await apiClient.put(`/api/apps/${id}/runner`, { executionRunnerId: runnerId })
  }


  async getMarketplaceCategories(): Promise<string[]> {
    const response = await apiClient.get<string[]>('/api/public/marketplace/categories')
    return response.data ?? []
  }

  /**
   * Update app settings (name, description, publicUrl, etc.)
   * Uses the general PUT /api/apps/{id} endpoint
   */
  async updateSettings(
    id: string,
    settings: {
      name?: string
      summary?: string
      description?: string
      publicUrl?: string
      requiresAuthentication?: boolean
      executionRunnerId?: string
      isProfileFeatured?: boolean
      isForkable?: boolean
      category?: string | null
      application?: ApplicationContract
    },
  ): Promise<void> {
    // Get current app and build update payload with only backend-expected fields
    const app = await this.get(id)
    const updatePayload = {
      id: app.id,
      name: settings.name ?? app.name,
      summary: settings.summary ?? app.summary ?? '',
      description: settings.description ?? app.description,
      isPublished: app.isPublished,
      isForkable: settings.isForkable ?? app.isForkable,
      publicUrl: settings.publicUrl ?? app.publicUrl,
      publishedAt: app.publishedAt,
      version: app.version,
      requiresAuthentication: settings.requiresAuthentication ?? app.requiresAuthentication,
      runtimeVisibility: app.runtimeVisibility,
      catalogVisibility: app.catalogVisibility,
      marketplacePreviewMode: app.marketplacePreviewMode,
      created: app.created,
      updated: app.updated,
      executionRunnerId: settings.executionRunnerId ?? app.executionRunnerId,
      isProfileFeatured: settings.isProfileFeatured ?? app.isProfileFeatured,
      definition: app.definition,
      thumbnailUrl: app.thumbnailUrl,
      screenshots: app.screenshots,
      category: settings.category !== undefined ? settings.category : app.category,
      tags: app.tags,
      application: settings.application ?? app.application,
    }
    await this.update(id, updatePayload)
  }

  /**
   * Upload app thumbnail/background image
   * POST /api/apps/{id}/upload-background
   */
  async uploadThumbnail(id: string, file: File): Promise<string> {
    const formData = new FormData()
    formData.append('file', file)

    const { data } = await apiClient.post<{ imageUrl: string }>(
      `/api/apps/${id}/upload-background`,
      formData,
      {
        headers: {
          'Content-Type': 'multipart/form-data',
        },
      },
    )
    return data.imageUrl
  }

  /**
   * Remove app thumbnail image by clearing the thumbnailUrl
   * Uses the general PUT /api/apps/{id} endpoint
   */
  async removeThumbnail(id: string): Promise<void> {
    const app = await this.get(id)
    const updatePayload = {
      id: app.id,
      name: app.name,
      summary: app.summary ?? '',
      description: app.description,
      isPublished: app.isPublished,
      isForkable: app.isForkable,
      publicUrl: app.publicUrl,
      publishedAt: app.publishedAt,
      version: app.version,
      requiresAuthentication: app.requiresAuthentication,
      runtimeVisibility: app.runtimeVisibility,
      catalogVisibility: app.catalogVisibility,
      marketplacePreviewMode: app.marketplacePreviewMode,
      created: app.created,
      updated: app.updated,
      executionRunnerId: app.executionRunnerId,
      isProfileFeatured: app.isProfileFeatured,
      definition: app.definition,
      thumbnailUrl: null,
      screenshots: app.screenshots,
      category: app.category,
      tags: app.tags,
    }
    await this.update(id, updatePayload)
  }

  async uploadScreenshot(id: string, file: File): Promise<AppScreenshot> {
    const formData = new FormData()
    formData.append('file', file)

    const { data } = await apiClient.post<AppScreenshot>(
      `/api/apps/${id}/screenshots`,
      formData,
      {
        headers: {
          'Content-Type': 'multipart/form-data',
        },
      },
    )

    return data
  }

  async deleteScreenshot(id: string, screenshotId: string): Promise<void> {
    await apiClient.delete(`/api/apps/${id}/screenshots/${screenshotId}`)
  }

  /** Puts the screenshots in this order. PUT /api/apps/{id}/screenshots/order */
  async reorderScreenshots(id: string, ids: string[]): Promise<void> {
    await apiClient.put(`/api/apps/${id}/screenshots/order`, { ids })
  }



  /** The stored files of an app, read-only (app managers and administrators). */
  async getSourceFileTree(appId: string): Promise<FileNode[]> {
    const { data } = await apiClient.get<{ files: string[] }>(`/api/apps/${appId}/source`)
    return this.buildFileTree(data.files ?? [], { includeMetadata: true })
  }

  /** The file's text, or null when it is binary or too large to preview. */
  async readSourceFile(appId: string, path: string): Promise<string | null> {
    const encoded = path.split('/').map(encodeURIComponent).join('/')
    const { data } = await apiClient.get<{ content: string; preview?: boolean }>(`/api/apps/${appId}/source/${encoded}`)
    return data.preview === false ? null : data.content ?? ''
  }

  /** An image from the app's source as a blob, fetched with the user's sign-in. */
  async readSourceImage(appId: string, path: string): Promise<Blob> {
    const encoded = path.split('/').map(encodeURIComponent).join('/')
    const { data } = await apiClient.get<Blob>(`/api/apps/${appId}/source/${encoded}`, { params: { raw: true }, responseType: 'blob' })
    return data
  }

  /**
   * Build file tree from flat list of file paths
   */
  buildFileTree(files: string[], options?: { includeMetadata?: boolean }): FileNode[] {
    const root: FileNode[] = []
    const folderMap = new Map<string, FileNode>()
    const includeMetadata = options?.includeMetadata ?? false

    const normalizedFiles = files
      .filter((f) => includeMetadata || f !== '_metadata.json')
      .map((f) => f.replace(/\\/g, '/'))
      .sort()

    for (const filePath of normalizedFiles) {
      const isDirectoryEntry = filePath.endsWith('/')
      const normalizedPath = isDirectoryEntry ? filePath.slice(0, -1) : filePath
      if (!normalizedPath) {
        continue
      }

      const parts = normalizedPath.split('/')
      let currentLevel = root
      let currentPath = ''

      for (let i = 0; i < parts.length; i++) {
        const part = parts[i]!
        currentPath = currentPath ? `${currentPath}/${part}` : part
        const isTerminal = i === parts.length - 1
        const isFile = isTerminal && !isDirectoryEntry

        if (isFile) {
          // Add file node
          const ext = part.split('.').pop() || ''
          currentLevel.push({
            key: currentPath,
            name: part,
            path: currentPath,
            type: 'file',
            extension: ext,
            icon: getFileIcon(part),
          })
        } else {
          // Add or get folder node
          if (!folderMap.has(currentPath)) {
            const folderNode: FileNode = {
              key: currentPath,
              name: part,
              path: currentPath,
              type: 'folder',
              icon: 'pi pi-folder',
              children: [],
              isOpen: true,
            }
            currentLevel.push(folderNode)
            folderMap.set(currentPath, folderNode)
          }
          currentLevel = folderMap.get(currentPath)!.children!
        }
      }
    }

    return this.sortFileNodes(root)
  }






  /**
   * Generate slug from app name
   */
  generateSlug(name: string): string {
    return name
      .toLowerCase()
      .replace(/[^a-z0-9]+/g, '-')
      .replace(/^-|-$/g, '')
  }

  /**
   * Set template (sample) status for an app — admin only
   * PUT /api/apps/{id}/sample
   */
  async setTemplateStatus(id: string, isSample: boolean, isFeatured: boolean = false): Promise<void> {
    await apiClient.put(`/api/apps/${id}/sample`, { isSample, isFeatured })
  }
}

export const appsService = new AppsService()
