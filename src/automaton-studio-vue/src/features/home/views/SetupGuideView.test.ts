// @vitest-environment jsdom
import { flushPromises, mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import { createPinia, setActivePinia } from 'pinia'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import SetupGuideView from './SetupGuideView.vue'
import { useAuthStore } from '@/features/auth/stores/auth.store'

const push = vi.fn()
const replace = vi.fn()
const route = vi.hoisted(() => ({ params: {} as Record<string, string>, query: {} as Record<string, string> }))
vi.mock('vue-router', () => ({ useRouter: () => ({ push, replace }), useRoute: () => route }))
const service = vi.hoisted(() => ({ get: vi.fn(), setHidden: vi.fn(), setNotNeeded: vi.fn() }))
vi.mock('../services/setup-guide.service', () => ({ setupGuideService: service }))
vi.mock('@/features/organizations/services/organizationsService', () => ({ organizationsService: { listOrganizations: vi.fn().mockResolvedValue([]) } }))
vi.mock('@/features/install/components/BackupKeyStep.vue', () => ({ default: { props: ['done'], template: '<div data-testid="step-key" />' } }))
vi.mock('@/features/settings/components/TwoFactorSection.vue', () => ({ default: { template: '<div data-testid="step-2fa" />' } }))
vi.mock('@/features/install/components/SmtpSettingsForm.vue', () => ({ default: { template: '<div data-testid="step-email" />' } }))
vi.mock('@/features/install/components/BackupStoragePanel.vue', () => ({ default: { template: '<div data-testid="step-storage" />' } }))
vi.mock('@/features/people/components/InvitePeopleDialog.vue', () => ({ default: { template: '<div data-testid="invite" />' } }))

const ids = ['backup-key', 'two-factor', 'email', 'off-site', 'people', 'first-app']
function answer(states: string[], hidden = false) {
  const steps = ids.map((id, i) => ({ id, title: `T-${id}`, detail: '', state: states[i], canSkip: i > 1, actionLabel: '', actionPath: '' }))
  return { steps, doneCount: states.filter((s) => s !== 'open').length, total: 6, hidden, finished: false }
}
const open = (...done: string[]) => ids.map((id) => (done.includes(id) ? 'done' : 'open'))

async function show() {
  const wrapper = mount(SetupGuideView, { global: { plugins: [PrimeVue] } })
  await flushPromises()
  return wrapper
}

describe('SetupGuideView', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    useAuthStore().user = { roles: ['SysAdmin'] } as never
    vi.clearAllMocks()
    route.params = {}
    route.query = {}
    service.get.mockResolvedValue(answer(open('backup-key', 'two-factor')))
  })

  it('opens at the next open step', async () => {
    const wrapper = await show()
    expect(wrapper.get('[data-testid=guide-step]').text()).toContain('T-email')
    expect(wrapper.find('[data-testid=step-email]').exists()).toBe(true)
  })

  it('opens the step named in the address, in any order', async () => {
    route.params = { step: 'backup-key' }
    service.get.mockResolvedValue(answer(open()))
    const wrapper = await show()
    expect(wrapper.find('[data-testid=step-key]').exists()).toBe(true)
    await wrapper.get('[data-testid=guide-nav-off-site]').trigger('click')
    expect(replace).toHaveBeenCalledWith(expect.objectContaining({ params: { step: 'off-site' } }))
  })

  it('has no "I don\'t need this" on the first two steps and has it on the others', async () => {
    route.params = { step: 'two-factor' }
    service.get.mockResolvedValue(answer(open()))
    expect((await show()).find('[data-testid=guide-skip]').exists()).toBe(false)
    route.params = { step: 'people' }
    expect((await show()).find('[data-testid=guide-skip]').exists()).toBe(true)
  })

  it('marks a step not needed and moves to the next open one', async () => {
    route.params = { step: 'email' }
    const wrapper = await show()
    service.get.mockResolvedValue(answer(['done', 'done', 'notNeeded', 'open', 'open', 'open']))
    await wrapper.get('[data-testid=guide-skip]').trigger('click')
    await flushPromises()
    expect(service.setNotNeeded).toHaveBeenCalledWith('email', true)
    expect(replace).toHaveBeenCalledWith(expect.objectContaining({ params: { step: 'off-site' } }))
  })

  it('hides the guide on Finish later and leaves', async () => {
    const wrapper = await show()
    await wrapper.get('[data-testid=setup-finish-later]').trigger('click')
    await flushPromises()
    expect(service.setHidden).toHaveBeenCalledWith(true)
    expect(push).toHaveBeenCalledWith('/')
  })
})
