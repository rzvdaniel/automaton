// @vitest-environment jsdom
import { describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import ToastService from 'primevue/toastservice'
import AppActivity from './AppActivity.vue'
import { actionSchedulesService } from '../services/action-schedules.service'
import { appsService } from '../services/apps.service'

vi.mock('@/shared/services/api/application-events.service', () => ({
  applicationEventsService: { getEvents: vi.fn().mockResolvedValue({ items: [] }) },
}))
vi.mock('../services/apps.service', () => ({ appsService: { listSecretHistory: vi.fn().mockResolvedValue([]), getOutput: vi.fn() } }))
vi.mock('../services/action-schedules.service', () => ({
  actionSchedulesService: { getLogs: vi.fn(), getResult: vi.fn() },
}))

const runs = [
  { id: 'r1', appId: 'a', moduleKey: 'nightly', status: 'Succeeded', createdAtUtc: '2026-11-08T03:00:00Z' },
  { id: 'r2', appId: 'a', moduleKey: 'sync', status: 'Failed', failureSummary: 'Boom', createdAtUtc: '2026-11-08T02:00:00Z' },
]

describe('AppActivity run output', () => {
  it('opens a run inline with a loading state, caches the output and keeps one row open', async () => {
    vi.mocked(actionSchedulesService.getLogs).mockResolvedValue([] as never)
    vi.mocked(actionSchedulesService.getResult).mockResolvedValue(null as never)
    const wrapper = mount(AppActivity, {
      props: { appId: 'a', executions: runs, liveOutputAvailable: false },
      global: { plugins: [PrimeVue, ToastService] },
    })
    await flushPromises()
    const rows = wrapper.findAll('[data-testid="activity-row"]')
    expect(rows[0]!.attributes('aria-expanded')).toBe('false')

    await rows[0]!.trigger('click')
    expect(wrapper.text()).toContain('Loading output')
    await flushPromises()
    expect(rows[0]!.attributes('aria-expanded')).toBe('true')
    expect(wrapper.find('[data-testid="run-output"]').exists()).toBe(true)

    await rows[1]!.trigger('keydown.enter')
    await flushPromises()
    expect(rows[0]!.attributes('aria-expanded')).toBe('false')
    expect(wrapper.findAll('[data-testid="run-output-box"]')).toHaveLength(1)

    await rows[0]!.trigger('click')
    await flushPromises()
    expect(actionSchedulesService.getLogs).toHaveBeenCalledTimes(2)
  })
})

describe('AppActivity copy for AI', () => {
  it('copies a failed run with its log, and offers it only on failures', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined)
    Object.assign(navigator, { clipboard: { writeText } })
    vi.mocked(actionSchedulesService.getLogs).mockResolvedValue({ available: true, content: 'step 1\nTOKEN=abc12345' } as never)
    vi.mocked(actionSchedulesService.getResult).mockResolvedValue(null as never)
    const wrapper = mount(AppActivity, {
      props: { appId: 'a', appName: 'Home', version: 'abc1234', executions: runs, liveOutputAvailable: false },
      global: { plugins: [PrimeVue, ToastService] },
    })
    await flushPromises()
    const buttons = wrapper.findAll('[data-testid="copy-for-ai"]')
    expect(buttons).toHaveLength(1)
    await buttons[0]!.trigger('click')
    await flushPromises()
    const text = writeText.mock.calls[0]![0] as string
    expect(text).toContain('Run sync')
    expect(text).toContain('Boom')
    expect(text).toContain('step 1')
    expect(text).not.toContain('abc12345')
    expect(wrapper.find('[data-testid="run-output-box"]').exists()).toBe(false)
  })
})

describe('AppActivity live output', () => {
  const open = async () => {
    const wrapper = mount(AppActivity, {
      props: { appId: 'a', executions: [], liveOutputAvailable: true },
      global: { plugins: [PrimeVue, ToastService], stubs: { teleport: true } },
    })
    await flushPromises()
    await wrapper.get('[data-testid="live-output"]').trigger('click')
    await flushPromises()
    return wrapper
  }
  const text = (wrapper: Awaited<ReturnType<typeof open>>) => wrapper.get('[data-testid="live-output-text"]').text()

  it('shows what the app printed before the page was opened, and Refresh shows newer lines', async () => {
    vi.mocked(appsService.getOutput)
      .mockResolvedValueOnce({ available: true, lines: ['started'], message: null })
      .mockResolvedValueOnce({ available: true, lines: ['started', 'later'], message: null })
    const wrapper = await open()
    expect(text(wrapper)).toBe('started')

    await wrapper.get('[data-testid="live-output-refresh"]').trigger('click')
    await flushPromises()
    expect(text(wrapper)).toBe('started\nlater')
  })

  it('says why there is nothing to show', async () => {
    vi.mocked(appsService.getOutput)
      .mockResolvedValueOnce({ available: true, lines: [], message: null })
      .mockResolvedValueOnce({ available: false, lines: [], message: 'The app is not running.' })
      .mockRejectedValueOnce(new Error('offline'))
    const wrapper = await open()
    expect(text(wrapper)).toBe('The app has printed nothing yet.')
    for (const expected of ['The app is not running.', 'could not be loaded']) {
      await wrapper.get('[data-testid="live-output-refresh"]').trigger('click')
      await flushPromises()
      expect(text(wrapper)).toContain(expected)
    }
  })
})
