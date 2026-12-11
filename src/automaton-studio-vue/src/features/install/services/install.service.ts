import axios from 'axios'
import apiClient from '@/shared/services/api/axios-instance'
import type { InstallCommand, InstallationStatusResponse, InstallationCheck, InstallationBackupStatus, InstallationUpdateStatus, InstallationSummary, RestoreCheckStatus, BackupStorageSummary, BackupStorageInput, BackupResults, BackupAlertAddresses } from '../types/install.types'

class InstallService {
  async getStatus(): Promise<InstallationStatusResponse> {
    const { data } = await apiClient.get<InstallationStatusResponse>('/api/install/status')
    return data
  }

  /** The running server version; signed-in users only (the anonymous status has none). */
  async getVersion(): Promise<string | null> {
    const { data } = await apiClient.get<{ version?: string | null }>('/api/install/version')
    return data.version ?? null
  }

  async check(setupToken = ''): Promise<InstallationCheck[]> {
    const { data } = await apiClient.post<InstallationCheck[]>('/api/install/checks', null, {
      headers: { 'X-Automaton-Setup-Token': setupToken },
    })
    return data
  }

  /** Counts, version and whether email is configured (system administrators). */
  async getSummary(): Promise<InstallationSummary> {
    const { data } = await apiClient.get<InstallationSummary>('/api/install/summary')
    return data
  }

  async getBackupStorage(): Promise<BackupStorageSummary> {
    const { data } = await apiClient.get<BackupStorageSummary>('/api/admin/installation/backup-storage')
    return data
  }

  async saveBackupStorage(input: BackupStorageInput): Promise<void> {
    await apiClient.put('/api/admin/installation/backup-storage', input)
  }

  async getBackupResults(): Promise<BackupResults> {
    const { data } = await apiClient.get<BackupResults>('/api/admin/installation/backup-storage/results')
    return data
  }

  async setBackupSchedule(keep: number, time: string): Promise<void> {
    await apiClient.put('/api/install/backups/schedule', { keep, time })
  }

  /** Asks the host to take a backup now (system administrators). */
  async startBackup(): Promise<void> {
    await apiClient.post('/api/install/backups')
  }

  async getBackups(): Promise<InstallationBackupStatus> {
    const { data } = await apiClient.get<InstallationBackupStatus>('/api/install/backups')
    return data
  }

  async getRestoreCheck(): Promise<RestoreCheckStatus> {
    const { data } = await apiClient.get<RestoreCheckStatus>('/api/install/backups/restore-check')
    return data
  }

  async setRestoreCheck(enabled: boolean, schedule: string): Promise<void> {
    await apiClient.put('/api/install/backups/restore-check', { enabled, schedule })
  }

  async getBackupAlerts(): Promise<boolean> {
    const { data } = await apiClient.get<{ enabled: boolean }>('/api/install/backups/alerts')
    return data.enabled
  }

  async setBackupAlerts(enabled: boolean): Promise<void> {
    await apiClient.put('/api/install/backups/alerts', { enabled })
  }

  async getBackupAlertAddresses(): Promise<BackupAlertAddresses> {
    const { data } = await apiClient.get<BackupAlertAddresses>('/api/install/backups/alerts/addresses')
    return data
  }

  async setBackupAlertAddresses(body: { webhook?: string; checkIn?: string }): Promise<void> {
    await apiClient.put('/api/install/backups/alerts/addresses', body)
  }

  async sendBackupTestAlert(): Promise<void> {
    await apiClient.post('/api/install/backups/alerts/test')
  }

  async runRestoreCheck(): Promise<void> {
    await apiClient.post('/api/install/backups/restore-check/run')
  }

  /** Restores one app's data from a backup still on the server (system administrators). */
  async restoreApp(appId: string, backup: string): Promise<void> {
    await apiClient.post(`/api/install/backups/apps/${appId}/restore`, { backup })
  }

  async getUpdate(): Promise<InstallationUpdateStatus> {
    const { data } = await apiClient.get<InstallationUpdateStatus>('/api/install/update')
    return data
  }

  async startUpdate(version = 'latest'): Promise<void> {
    await apiClient.post('/api/install/update', { version })
  }

  /** Whether this sign-in still has a backup key to save; any failure counts as no, so nobody sees an error about it. */
  async isBackupKeyPending(): Promise<boolean> {
    try {
      const { data } = await apiClient.get<{ pending: boolean }>('/api/install/backup-key/pending')
      return data.pending === true
    } catch {
      return false
    }
  }

  /** The private backup key during first setup; null once it was confirmed or when there is none to show. */
  async getBackupKey(): Promise<string | null> {
    try {
      const { data } = await apiClient.get<{ key: string }>('/api/install/backup-key')
      return data.key
    } catch (error) {
      if (axios.isAxiosError(error) && error.response?.status === 404) return null
      throw error
    }
  }

  async confirmBackupKey(key: string): Promise<void> {
    await apiClient.post('/api/install/backup-key/confirm', { key })
  }

  async testBackupKey(key: string): Promise<void> {
    await apiClient.post('/api/install/backup-key/test', { key })
  }

  async install(command: InstallCommand, setupToken: string): Promise<void> {
    await apiClient.post('/api/install', command, {
      headers: { 'X-Automaton-Setup-Token': setupToken },
    })
  }
}
export const installService = new InstallService()
