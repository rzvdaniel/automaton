import { describe, it, expect, vi } from 'vitest'
import type { AxiosAdapter, AxiosError } from 'axios'
import apiClient from './axios-instance'

describe('apiClient two-factor routes', () => {
  it('rejects a wrong code with 401 without refreshing or retrying', async () => {
    const adapter = vi.fn<AxiosAdapter>().mockImplementation((config) =>
      Promise.reject({ config, response: { status: 401, data: {}, config }, isAxiosError: true }),
    )
    await expect(
      apiClient.post('/api/Account/two-factor', { code: '000000' }, { adapter }),
    ).rejects.toMatchObject({ response: { status: 401 } } as Partial<AxiosError>)
    expect(adapter).toHaveBeenCalledTimes(1)
  })
})
