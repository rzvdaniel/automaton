import { afterEach, describe, expect, it, vi } from 'vitest'

const mocks = vi.hoisted(() => ({ post: vi.fn() }))
vi.mock('@/shared/services/api/axios-instance', () => ({
  default: { post: mocks.post },
  tokenStorage: { setAccessToken: vi.fn() },
}))

async function service() {
  vi.resetModules()
  return import('./companySignIn.service')
}

describe('company sign-in addresses', () => {
  afterEach(() => {
    vi.unstubAllEnvs()
    vi.clearAllMocks()
  })

  it('opens the start address on the API address when Studio and the API differ', async () => {
    vi.stubEnv('VITE_API_BASE_URL', 'https://api.example.com/')
    const { companyStartUrl } = await service()
    expect(companyStartUrl()).toBe('https://api.example.com/api/Account/company/start')
  })

  it('opens linking and the test on the API address', async () => {
    vi.stubEnv('VITE_API_BASE_URL', 'https://api.example.com')
    mocks.post.mockResolvedValue({ data: { startUrl: '/api/Account/company/link/start?ticket=t' } })
    const { companySignInService } = await service()
    expect(await companySignInService.requestLink()).toBe('https://api.example.com/api/Account/company/link/start?ticket=t')
    mocks.post.mockResolvedValue({ data: { startUrl: '/api/Account/company/test/start?ticket=x' } })
    expect(await companySignInService.startTest()).toBe('https://api.example.com/api/Account/company/test/start?ticket=x')
  })

  it('keeps the same-origin address when Studio and the API share one address', async () => {
    vi.stubEnv('VITE_API_BASE_URL', '')
    const { companyStartUrl } = await service()
    expect(companyStartUrl()).toBe('/api/Account/company/start')
  })
})
