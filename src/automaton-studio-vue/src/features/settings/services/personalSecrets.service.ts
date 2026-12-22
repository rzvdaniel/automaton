import apiClient from '@/shared/services/api/axios-instance'

export interface PersonalSecret {
  name: string
  version: number
  updatedAtUtc: string
  description?: string | null
}

export const personalSecretsService = {
  async list(): Promise<PersonalSecret[]> {
    const { data } = await apiClient.get<PersonalSecret[]>('/api/user/secrets')
    return data
  },
  async set(name: string, value: string, description?: string): Promise<PersonalSecret> {
    const { data } = await apiClient.put<PersonalSecret>(`/api/user/secrets/${encodeURIComponent(name)}`, { value, description: description || null })
    return data
  },
  async remove(name: string): Promise<void> {
    await apiClient.delete(`/api/user/secrets/${encodeURIComponent(name)}`)
  },
}

export function isValidSecretName(name: string): boolean {
  return /^[A-Z_][A-Z0-9_]*$/.test(name) && !name.startsWith('AUTOMATON_')
}
