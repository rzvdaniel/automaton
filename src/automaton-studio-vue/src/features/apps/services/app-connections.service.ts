import apiClient from '@/shared/services/api/axios-instance'
import type { SharingAudience } from '../types/apps.types'

export interface ConnectionParty {
  id: string
  name: string
  owner: string
  source?: string | null
  address?: string | null
  audience: SharingAudience
  available: boolean
}

export interface AppConnection {
  name: string
  status: 'choose-app' | 'offer-missing' | 'waiting' | 'rejected' | 'approved'
  /** The app that asks. */
  app: ConnectionParty
  /** The app it uses; missing until a person chooses it. */
  provider?: ConnectionParty | null
  wantedApp: string
  offer: string
  /** Claims of the offering app, shown as plain text next to the real paths. */
  summary?: string | null
  cannot?: string | null
  allowed: string[]
  waiting: string[]
  declined: string[]
  approvalAllows: string[]
  needsAdministrator: boolean
  alsoUses: string[]
  choices: { id: string; name: string; suggested: boolean }[]
  /** Sent back with a decision, so it covers exactly what was shown. */
  fingerprint?: string | null
  decidedAtUtc?: string | null
  decidedBy?: string | null
  lastUsedAtUtc?: string | null
  canApprove: boolean
  canReject: boolean
}

export interface AppConnections {
  canUse: AppConnection[]
  usedBy: AppConnection[]
}

/** An app that could be used, as shown before the asking app is installed. */
export interface ConnectionOption {
  id: string
  name: string
  owner: string
  source?: string | null
  suggested: boolean
  summary?: string | null
  cannot?: string | null
  rules: string[]
  needsAdministrator: boolean
  canApprove: boolean
  /** The person manages it themselves; being an administrator is not enough. */
  yours: boolean
}

const base = (appId: string, name: string) => `/api/apps/${appId}/connections/${encodeURIComponent(name)}`

export const appConnectionsService = {
  async get(appId: string, timeout?: number): Promise<AppConnections> {
    return (await apiClient.get(`/api/apps/${appId}/connections`, { timeout })).data
  },
  async options(app: string, offer: string): Promise<ConnectionOption[]> {
    return (await apiClient.get('/api/app-connections/options', { params: { app, offer } })).data
  },
  async choose(connection: { app: { id: string }; name: string }, appId: string): Promise<void> {
    await apiClient.put(`${base(connection.app.id, connection.name)}/app`, { appId })
  },
  async decide(connection: AppConnection, approved: boolean): Promise<void> {
    await apiClient.put(`${base(connection.app.id, connection.name)}/decision`, { approved, fingerprint: connection.fingerprint })
  },
  async renewToken(connection: AppConnection): Promise<void> {
    await apiClient.post(`${base(connection.app.id, connection.name)}/token`)
  },
  async remove(connection: AppConnection): Promise<void> {
    await apiClient.delete(base(connection.app.id, connection.name))
  },
}
