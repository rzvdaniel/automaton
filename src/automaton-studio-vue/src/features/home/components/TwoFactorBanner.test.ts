// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import { createPinia, setActivePinia } from 'pinia'
import TwoFactorBanner from './TwoFactorBanner.vue'
import { useAuthStore } from '@/features/auth/stores/auth.store'

const api = vi.hoisted(() => ({ twoFactorEnabled: vi.fn(), getStoredAccessToken: vi.fn().mockReturnValue(null) }))
vi.mock('@/features/auth/services/auth.service', () => ({ authService: api }))
vi.mock('vue-router', () => ({
  RouterLink: { props: ['to'], template: '<a :href="to"><slot :href="to" /></a>' },
}))

async function build(roles: string[] = ['User']) {
  const auth = useAuthStore()
  auth.user = { id: 'u1', roles } as never
  const w = mount(TwoFactorBanner, { global: { plugins: [PrimeVue] } })
  await flushPromises()
  return w
}
const banner = '[data-testid=two-factor-banner]'

describe('two-factor banner', () => {
  beforeEach(() => { setActivePinia(createPinia()); localStorage.clear() })
  afterEach(() => vi.clearAllMocks())

  it('shows when two-factor is off', async () => {
    api.twoFactorEnabled.mockResolvedValue(false)
    const w = await build()
    expect(w.find(banner).exists()).toBe(true)
    expect(w.find('[data-testid=two-factor-banner-admin]').exists()).toBe(false)
  })

  it('is hidden when two-factor is on', async () => {
    api.twoFactorEnabled.mockResolvedValue(true)
    expect((await build()).find(banner).exists()).toBe(false)
  })

  it('is hidden when the status cannot be loaded', async () => {
    api.twoFactorEnabled.mockRejectedValue(new Error('x'))
    expect((await build()).find(banner).exists()).toBe(false)
  })

  it('dismisses and stays dismissed for that user', async () => {
    api.twoFactorEnabled.mockResolvedValue(false)
    const w = await build()
    await w.get('[data-testid=two-factor-banner-dismiss]').trigger('click')
    expect(w.find(banner).exists()).toBe(false)
    expect((await build()).find(banner).exists()).toBe(false)
  })

  it('adds the administrator text for administrators', async () => {
    api.twoFactorEnabled.mockResolvedValue(false)
    expect((await build(['Admin'])).get('[data-testid=two-factor-banner-admin]').text()).toContain('restore, deploy and delete')
  })

  it('links Set up to the Account tab', async () => {
    api.twoFactorEnabled.mockResolvedValue(false)
    expect((await build()).get('[data-testid=two-factor-banner-setup]').attributes('href')).toBe('/settings#account')
  })
})
