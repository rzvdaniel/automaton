import apiClient, { tokenStorage } from '@/shared/services/api/axios-instance'
import type { LoginResponse } from '@/features/auth/types/auth.types'

export interface CompanyPublicInfo { provider: string; required: boolean }
export interface CompanyLinkStatus { linked: boolean; passwordAllowed: boolean }
export interface CompanySettingsView {
  provider: string
  tenantOrDomain: string
  clientId: string
  secretIsSet: boolean
  requireForEveryone: boolean
  updatedAt: string
  lastTestAt: string | null
  lastTestPassed: boolean | null
  lastTestError: string | null
  peopleToUnlink: number
}
export interface CompanyState {
  working: CompanySettingsView | null
  waiting: CompanySettingsView | null
  signInRedirectUrl: string
  testRedirectUrl: string
}
export interface CompanySaveRequest { provider: string; tenantOrDomain: string; clientId: string; clientSecret: string }

const root = '/api/Account/company'
const admin = '/api/admin/company-sign-in'

async function orNull<T>(request: Promise<{ data: T }>): Promise<T | null> {
  try {
    return (await request).data
  } catch {
    return null
  }
}

export const companyUnavailable = 'Company sign-in is not available right now. Try again later.'

export function apiAddress(path: string): string {
  return `${(import.meta.env.VITE_API_BASE_URL || '').replace(/\/+$/, '')}${path}`
}

export const companyStartUrl = () => apiAddress(`${root}/start`)

export function goTo(url: string): void {
  window.location.assign(url)
}

export const companySignInService = {
  async publicInfo(): Promise<CompanyPublicInfo | null> {
    const info = await orNull(apiClient.get<CompanyPublicInfo & { enabled: boolean }>(`${root}/provider`))
    return info?.enabled ? { provider: info.provider, required: info.required } : null
  },

  async exchange(): Promise<LoginResponse> {
    const { data } = await apiClient.post<LoginResponse>(`${root}/exchange`)
    if (data.status !== 'challenge') tokenStorage.setAccessToken(data.accessToken)
    return data
  },

  async linkStatus(): Promise<CompanyLinkStatus | null> {
    const status = await orNull(apiClient.get<CompanyLinkStatus & { enabled: boolean }>(`${root}/link`))
    return status?.enabled ? { linked: status.linked, passwordAllowed: status.passwordAllowed } : null
  },

  async requestLink(code?: string): Promise<string> {
    const { data } = await apiClient.post<{ startUrl: string }>(`${root}/link`, { code })
    return apiAddress(data.startUrl)
  },

  state: () => orNull(apiClient.get<CompanyState>(admin)),

  async save(request: CompanySaveRequest): Promise<CompanySettingsView> {
    const { data } = await apiClient.put<CompanySettingsView>(admin, {
      provider: request.provider, tenantOrDomain: request.tenantOrDomain, clientId: request.clientId, clientSecret: request.clientSecret,
    })
    return data
  },

  async startTest(): Promise<string> {
    const { data } = await apiClient.post<{ startUrl: string }>(`${admin}/test`)
    return apiAddress(data.startUrl)
  },

  async turnOff(): Promise<void> {
    await apiClient.delete(admin)
  },

  async setRequire(require: boolean): Promise<void> {
    await apiClient.put(`${admin}/require`, { require })
  },

  userStatus: (userId: string) => orNull(apiClient.get<CompanyLinkStatus>(`${admin}/users/${userId}`)),

  async setPasswordAllowed(userId: string, allowed: boolean): Promise<void> {
    await apiClient.put(`${admin}/users/${userId}/password`, { allowed })
  },

  async unlink(userId: string): Promise<void> {
    await apiClient.delete(`${admin}/users/${userId}/link`)
  },
}

export function providerName(provider: string): string {
  return provider === 'Google' ? 'Google' : 'Microsoft'
}
