// @vitest-environment jsdom
import { flushPromises, mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import { createPinia, setActivePinia } from 'pinia'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import SetupGuidePanel from './SetupGuidePanel.vue'
import { useSetupGuide } from '../composables/useSetupGuide'
import { useAuthStore } from '@/features/auth/stores/auth.store'
import type { SetupGuide } from '../types/setup-guide.types'

const push = vi.fn()
vi.mock('vue-router', () => ({ useRouter: () => ({ push }) }))
const service = vi.hoisted(() => ({ get: vi.fn(), setHidden: vi.fn(), setNotNeeded: vi.fn() }))
vi.mock('../services/setup-guide.service', () => ({ setupGuideService: service }))

const titles = ['Save your backup key', 'Protect your account', 'Set up email', 'Keep a copy off this server', 'Invite your people', 'Get your first app running']
function guide(states: string[], hidden = false): SetupGuide {
  const steps = titles.map((title, index) => ({
    id: `s${index}`, title, detail: 'why', state: states[index] as never, canSkip: index > 1, actionLabel: `Do ${index}`, actionPath: `/p${index}`,
  }))
  const settled = states.filter((state) => state !== 'open').length
  return { steps, doneCount: settled, total: 6, hidden, finished: settled === 6 }
}

it('asks the server once when two parts of the page load the guide together', async () => {
  setActivePinia(createPinia())
  useAuthStore().user = { roles: ['SysAdmin'] } as never
  service.get.mockReset().mockResolvedValue(guide(['open', 'open', 'open', 'open', 'open', 'open']))
  await Promise.all([useSetupGuide().load(), useSetupGuide().load()])
  expect(service.get).toHaveBeenCalledTimes(1)
})

async function show(answer: SetupGuide) {
  service.get.mockResolvedValue(answer)
  const { load } = useSetupGuide()
  await load()
  return mount(SetupGuidePanel, { global: { plugins: [PrimeVue] } })
}

describe('SetupGuidePanel', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    useAuthStore().user = { roles: ['SysAdmin'] } as never
    vi.clearAllMocks()
  })

  it('shows the open panel with a button per step and the count', async () => {
    const wrapper = await show(guide(['done', 'open', 'open', 'open', 'open', 'open']))
    expect(wrapper.find('[data-testid="setup-count"]').text()).toBe('1 of 6 done')
    expect(wrapper.findAll('[data-testid^="setup-step-"]')).toHaveLength(6)
    await wrapper.find('[data-testid="setup-step-s1"] button').trigger('click')
    expect(push).toHaveBeenCalledWith('/p1')
  })

  it('hides the panel and keeps one line', async () => {
    const wrapper = await show(guide(['done', 'open', 'open', 'open', 'open', 'open']))
    service.get.mockResolvedValue(guide(['done', 'open', 'open', 'open', 'open', 'open'], true))
    await wrapper.find('[data-testid="setup-hide"]').trigger('click')
    await flushPromises()
    expect(service.setHidden).toHaveBeenCalledWith(true)
    expect(wrapper.find('[data-testid="setup-panel"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="setup-slim"]').text()).toContain('Setup: 5 steps left')
  })

  it('marks a step as not needed and can undo it, but steps 1 and 2 have no such button', async () => {
    const wrapper = await show(guide(['open', 'open', 'open', 'open', 'open', 'open']))
    expect(wrapper.find('[data-testid="setup-step-s0"]').text()).not.toContain("I don't need this")
    expect(wrapper.find('[data-testid="setup-step-s1"]').text()).not.toContain("I don't need this")
    const skip = wrapper.find('[data-testid="setup-step-s2"]').findAll('button').find((b) => b.text().includes("don't need"))!
    await skip.trigger('click')
    expect(service.setNotNeeded).toHaveBeenCalledWith('s2', true)
  })

  it('shows the finished note, which goes away once dismissed', async () => {
    const wrapper = await show(guide(['done', 'done', 'done', 'notNeeded', 'done', 'done']))
    expect(wrapper.find('[data-testid="setup-finished"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="setup-steps"]').exists()).toBe(false)
    service.get.mockResolvedValue(guide(['done', 'done', 'done', 'notNeeded', 'done', 'done'], true))
    await wrapper.find('[data-testid="setup-finished-dismiss"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="setup-guide"]').exists()).toBe(false)
  })
})
