import { afterEach, beforeEach, describe, it, expect, vi } from 'vitest'
import axios, { type AxiosAdapter, type AxiosError } from 'axios'
import apiClient, { endSession, refreshSession, setUnauthorizedCallback } from './axios-instance'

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

describe('renewing the Studio sign-in', () => {
  const failure = (status?: number) => Object.assign(new Error('failed'), { isAxiosError: true, response: status ? { status } : undefined })
  const signedOut = vi.fn()
  const post = vi.spyOn(axios, 'post')
  let answered = false
  // Refuses until a renewal succeeded, as the API does with an access token that ran out.
  const adapter: AxiosAdapter = (config) =>
    answered ? Promise.resolve({ data: 'ok', status: 200, statusText: '', headers: {}, config }) : Promise.reject({ config, response: { status: 401, data: {}, config }, isAxiosError: true })

  beforeEach(() => {
    vi.useFakeTimers()
    post.mockReset()
    signedOut.mockReset()
    answered = false
    setUnauthorizedCallback(signedOut)
  })
  afterEach(() => {
    vi.useRealTimers()
    vi.unstubAllGlobals()
  })
  const renewed = () => {
    answered = true
    return Promise.resolve({ data: { accessToken: 'new' } })
  }

  it('asks once for many requests and takes turns with other tabs', async () => {
    const request = vi.fn((_name: string, run: () => Promise<unknown>) => run())
    vi.stubGlobal('navigator', { locks: { request } })
    post.mockImplementation(renewed)
    const [first, second] = await Promise.all([apiClient.get('/a', { adapter }), apiClient.get('/b', { adapter }), refreshSession()])
    expect([first.data, second.data]).toEqual(['ok', 'ok'])
    expect(post).toHaveBeenCalledTimes(1)
    expect(request).toHaveBeenCalledWith('automaton-studio-session-refresh', expect.any(Function))
  })

  it('signs out in turn with renewals, and also when the lock stays taken', async () => {
    const request = vi.fn((_name: string, _options: unknown, run: () => Promise<unknown>) => run())
    vi.stubGlobal('navigator', { locks: { request } })
    post.mockResolvedValue({})
    await endSession()
    expect(post).toHaveBeenCalledTimes(1)
    request.mockRejectedValueOnce(new DOMException('took too long', 'TimeoutError'))
    await endSession()
    expect(post).toHaveBeenCalledTimes(2)
    expect(post.mock.calls[1]?.[0]).toContain('/api/Token/Logout')
  })

  it('stays signed in when another tab replaced the cookie first', async () => {
    post.mockRejectedValueOnce(failure(401)).mockImplementationOnce(renewed)
    const answer = apiClient.get('/a', { adapter })
    await vi.runAllTimersAsync()
    expect((await answer).data).toBe('ok')
    expect(signedOut).not.toHaveBeenCalled()
  })

  it.each([undefined, 502, 429])('does not sign out when the server gives no real answer (%s)', async (status) => {
    post.mockRejectedValue(failure(status))
    const answer = expect(apiClient.get('/a', { adapter })).rejects.toThrow()
    await vi.runAllTimersAsync()
    await answer
    expect(post).toHaveBeenCalledTimes(3)
    expect(signedOut).not.toHaveBeenCalled()
  })

  it('signs out when the server refuses twice', async () => {
    post.mockRejectedValue(failure(401))
    const answer = expect(apiClient.get('/a', { adapter })).rejects.toThrow()
    await vi.runAllTimersAsync()
    await answer
    expect(signedOut).toHaveBeenCalledTimes(1)
  })
})
