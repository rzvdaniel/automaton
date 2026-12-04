import apiClient from '@/shared/services/api/axios-instance'
import type { FileNode } from '@/features/apps/types/apps.types'
import { appsService } from '@/features/apps/services/apps.service'
import type { AdminAppDetails, AdminAppModerationRequest } from '../types/admin.types'

export interface AdminAppPermissionStatus { permission: string; approved: boolean; status: string }

export interface AdminAppListItem {
  id: string
  name: string
  publicUrl?: string | null
  isPublished: boolean
  accessStatus: string
  updated: string
  ownerUserId?: string | null
  ownerName: string
  ownerEmail: string
  waitingPermissions: string[]
  health: string
}

export interface AdminAppListResponse { items: AdminAppListItem[]; total: number; waitingForApprovalTotal: number; failingTotal: number }

export interface AdminAppListQuery { search?: string; waiting?: boolean; failing?: boolean; page?: number; pageSize?: number }

class AdminAppsService {
  private encodePath(path: string): string {
    return path.split('/').map(encodeURIComponent).join('/')
  }

  async listApps(query: AdminAppListQuery = {}): Promise<AdminAppListResponse> {
    const { data } = await apiClient.get<AdminAppListResponse>('/api/admin/apps', {
      params: {
        search: query.search || undefined,
        waiting: query.waiting || undefined,
        failing: query.failing || undefined,
        page: query.page ?? 1,
        pageSize: query.pageSize ?? 25,
      },
    })
    return data
  }

  async getApp(appId: string): Promise<AdminAppDetails> {
    const { data } = await apiClient.get<AdminAppDetails>(`/api/admin/apps/${appId}`)
    return data
  }

  async getRootFileTree(appId: string): Promise<FileNode[]> {
    const { data } = await apiClient.get<{ success: boolean; files: string[] }>(`/api/admin/apps/${appId}/filesystem/root`)
    return appsService.buildFileTree(data.files ?? [], { includeMetadata: true })
  }

  async readRootFile(appId: string, path: string): Promise<string> {
    const encodedPath = this.encodePath(path)
    const { data } = await apiClient.get<{ success: boolean; content: string }>(`/api/admin/apps/${appId}/filesystem/root/${encodedPath}`)
    return data.content ?? ''
  }

  async unpublish(appId: string): Promise<void> {
    await apiClient.post(`/api/admin/apps/${appId}/unpublish`, {})
  }

  async updateModeration(appId: string, request: AdminAppModerationRequest): Promise<void> {
    await apiClient.put(`/api/admin/apps/${appId}/moderation`, request)
  }

  /** Permission requests waiting for a system administrator (the endpoint is SysAdmin-only). */
  async waitingCount(): Promise<number> {
    try {
      return (await this.listApps({ waiting: true, pageSize: 1 })).waitingForApprovalTotal
    } catch {
      return 0
    }
  }

  async getPermissions(appId: string): Promise<AdminAppPermissionStatus[]> {
    const { data } = await apiClient.get<AdminAppPermissionStatus[]>(`/api/admin/apps/${appId}/permissions`)
    return data
  }

  async setPermission(appId: string, permission: string, approved: boolean): Promise<AdminAppPermissionStatus[]> {
    const { data } = await apiClient.put<AdminAppPermissionStatus[]>(
      `/api/admin/apps/${appId}/permissions/${encodeURIComponent(permission)}`, { approved })
    return data
  }

  /** Every machine with a Runner and whether the app may run maintenance (runner:maintain) on it. */
  async getRunnerPermissions(appId: string): Promise<RunnerMaintenancePermission[]> {
    const { data } = await apiClient.get<RunnerMaintenancePermission[]>(`/api/admin/apps/${appId}/runner-permissions`)
    return data
  }

  async setRunnerPermission(appId: string, runnerId: string, approved: boolean): Promise<RunnerMaintenancePermission[]> {
    const { data } = await apiClient.put<RunnerMaintenancePermission[]>(
      `/api/admin/apps/${appId}/runner-permissions/${runnerId}`, { approved })
    return data
  }

  /** Machines where the app may run any command as root (runner:host-exec), with whether the approval still matches its code. */
  async getHostExecPermissions(appId: string): Promise<HostExecPermission[]> {
    const { data } = await apiClient.get<HostExecPermission[]>(`/api/admin/apps/${appId}/runner-permissions`, { params: { permission: 'runner:host-exec' } })
    return data
  }

  async setHostExecPermission(appId: string, runnerId: string, approved: boolean): Promise<HostExecPermission[]> {
    const { data } = await apiClient.put<HostExecPermission[]>(
      `/api/admin/apps/${appId}/runner-permissions/${runnerId}`, { approved }, { params: { permission: 'runner:host-exec' } })
    return data
  }

  /** The server-wide switch for runner:host-exec; turning it off revokes every approval. */
  async getHostExecEnabled(): Promise<boolean> {
    const { data } = await apiClient.get<{ enabled: boolean }>('/api/admin/host-exec')
    return data.enabled
  }

  async setHostExecEnabled(enabled: boolean): Promise<boolean> {
    const { data } = await apiClient.put<{ enabled: boolean }>('/api/admin/host-exec', { enabled })
    return data.enabled
  }
}

export interface HostExecPermission {
  runnerId: string
  name: string
  approved: boolean
  /** Approved, but the app's code or owner changed since: it must be approved again. */
  suspended: boolean
  approvedFor: string | null
  currentCode: string
}

export interface RunnerMaintenancePermission {
  runnerId: string
  name: string
  approved: boolean
}

export const adminAppsService = new AdminAppsService()
