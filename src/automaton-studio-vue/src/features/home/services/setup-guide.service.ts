import apiClient from '@/shared/services/api/axios-instance'
import type { SetupGuide } from '../types/setup-guide.types'

const base = '/api/admin/setup-guide'

export const setupGuideService = {
  async get(): Promise<SetupGuide> {
    const { data } = await apiClient.get<SetupGuide>(base)
    return data
  },
  async setNotNeeded(stepId: string, notNeeded: boolean): Promise<void> {
    if (notNeeded) await apiClient.put(`${base}/steps/${stepId}/not-needed`)
    else await apiClient.delete(`${base}/steps/${stepId}/not-needed`)
  },
  async setHidden(hidden: boolean): Promise<void> {
    await apiClient.put(`${base}/hidden`, { hidden })
  },
}
