// @vitest-environment jsdom
import { flushPromises, mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import { createPinia, setActivePinia } from 'pinia'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import AppSidebar from './AppSidebar.vue'
import { useAuthStore } from '@/features/auth/stores/auth.store'

const push = vi.fn()
vi.mock('vue-router', () => ({ useRouter: () => ({ push }), useRoute: () => ({ path: '/' }) }))
vi.mock('@/features/organizations/composables/useOrganizationRole', async () => {
  const { ref } = await import('vue')
  return { useOrganizationRole: () => ({ isAppUserOnly: ref(false), loadOrganizations: vi.fn(), loading: ref(false) }) }
})
vi.mock('@/features/admin/services/adminAppsService', () => ({ adminAppsService: { waitingCount: vi.fn().mockResolvedValue(0) } }))
vi.mock('@/features/install/services/install.service', () => ({ installService: { getVersion: vi.fn().mockResolvedValue('1.0.0') } }))
const guideService = vi.hoisted(() => ({ get: vi.fn() }))
vi.mock('@/features/home/services/setup-guide.service', () => ({ setupGuideService: guideService }))

const answer = (doneCount: number) => ({ steps: [], doneCount, total: 6, hidden: true, finished: doneCount === 6 })

describe('AppSidebar setup entry', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    vi.clearAllMocks()
  })

  it('shows "Finish setup · N of 6" to a system administrator while a step is open, even when hidden on Home', async () => {
    useAuthStore().user = { roles: ['SysAdmin'] } as never
    guideService.get.mockResolvedValue(answer(1))
    const wrapper = mount(AppSidebar, { global: { plugins: [PrimeVue] } })
    await flushPromises()
    expect(wrapper.get('[data-testid="rail-setup"]').text()).toContain('Finish setup · 1 of 6')
    await wrapper.get('[data-testid="rail-setup"]').trigger('click')
    expect(push).toHaveBeenCalledWith('/server/setup')
  })

  it('goes away when every step is settled', async () => {
    useAuthStore().user = { roles: ['SysAdmin'] } as never
    guideService.get.mockResolvedValue(answer(6))
    const wrapper = mount(AppSidebar, { global: { plugins: [PrimeVue] } })
    await flushPromises()
    expect(wrapper.find('[data-testid="rail-setup"]').exists()).toBe(false)
  })

  it('is never shown to a member', async () => {
    useAuthStore().user = { roles: ['User'] } as never
    const wrapper = mount(AppSidebar, { global: { plugins: [PrimeVue] } })
    await flushPromises()
    expect(wrapper.find('[data-testid="rail-setup"]').exists()).toBe(false)
    expect(guideService.get).not.toHaveBeenCalled()
  })
})
