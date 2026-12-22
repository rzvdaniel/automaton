/** Your personal vault: write-only secrets that belong to you, not to an app. Values are never returned. */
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

/** An environment variable name, as the server requires: capitals, digits and underscores, no leading digit, not AUTOMATON_. */
export function isValidSecretName(name: string): boolean {
  return /^[A-Z_][A-Z0-9_]*$/.test(name) && !name.startsWith('AUTOMATON_')
}
