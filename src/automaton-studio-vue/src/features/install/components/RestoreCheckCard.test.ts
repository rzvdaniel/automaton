// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import RestoreCheckCard from './RestoreCheckCard.vue'
import { installService } from '../services/install.service'
import type { RestoreCheckResult, RestoreCheckStatus } from '../types/install.types'

vi.mock('../services/install.service', () => ({
  installService: { getRestoreCheck: vi.fn(), setRestoreCheck: vi.fn(), runRestoreCheck: vi.fn() },
}))

const result = (over: Partial<RestoreCheckResult> = {}): RestoreCheckResult => ({
  state: 'proven', checkedAt: new Date(Date.now() - 2 * 86400_000).toISOString(), message: null, backup: 'b', checks: [],
  tables: 14, apps: 6, restoreSeconds: 240, encryptedFileTested: true, ...over,
})
const status = (over: Partial<RestoreCheckStatus> = {}): RestoreCheckStatus => ({
  enabled: true, schedule: 'weekly', nextRunAt: '2030-01-06T03:00:00Z', latest: result(), history: [result(), result({ state: 'failed', message: 'counts differ' })],
  triggerAvailable: true, requestPending: false, ...over,
})
async function mountWith(s: RestoreCheckStatus) {
  vi.mocked(installService.getRestoreCheck).mockResolvedValue(s)
  const wrapper = mount(RestoreCheckCard, { global: { plugins: [PrimeVue] } })
  await flushPromises()
  return wrapper
}

vi.stubGlobal('matchMedia', () => ({ matches: false, addEventListener: vi.fn(), removeEventListener: vi.fn(), addListener: vi.fn(), removeListener: vi.fn() }))

describe('RestoreCheckCard', () => {
  beforeEach(() => vi.mocked(installService.getRestoreCheck).mockReset())

  it('says proven with counts, duration and the schedule in words', async () => {
    const w = await mountWith(status())
    const text = w.get('[data-test=restore-state]').text()
    expect(text).toContain('Restore proven 2 days ago')
    expect(text).toContain('14 tables, 6 apps, restored in 4 minutes')
    expect(text).toContain('Runs weekly, next on')
  })

  it('describes failed, skipped, never, off and unscheduled', async () => {
    expect((await mountWith(status({ latest: result({ state: 'failed', message: 'counts differ' }) }))).get('[data-test=restore-state]').text()).toContain('failed')
    expect((await mountWith(status({ latest: result({ state: 'skipped', message: 'no backup yet' }) }))).get('[data-test=restore-state]').text()).toContain('skipped: no backup yet')
    expect((await mountWith(status({ latest: null }))).get('[data-test=restore-state]').text()).toContain('Not yet proven')
    expect((await mountWith(status({ enabled: false }))).get('[data-test=restore-state]').text()).toContain('Restore check is off. Turn it on to prove your backups restore')
    expect((await mountWith(status({ triggerAvailable: false }))).get('[data-test=restore-state]').text()).toContain('The restore check is not scheduled')
  })

  it('always shows the fixed line and the history table', async () => {
    const w = await mountWith(status({ enabled: false }))
    expect(w.get('[data-test=restore-fixed-line]').text()).toContain('Yours to keep: your backup key, your bucket account')
    expect(w.findAll('[data-test=restore-history-row]')).toHaveLength(2)
  })

  it('Check now requests a run and the switch saves the setting', async () => {
    const w = await mountWith(status())
    await w.get('[data-test=restore-run]').trigger('click')
    expect(installService.runRestoreCheck).toHaveBeenCalled()
    await w.findComponent({ name: 'ToggleSwitch' }).vm.$emit('update:modelValue', false)
    await flushPromises()
    expect(installService.setRestoreCheck).toHaveBeenCalledWith(false, 'weekly')
  })

  it('saves a changed schedule', async () => {
    const w = await mountWith(status())
    await w.findComponent({ name: 'Select' }).vm.$emit('update:modelValue', 'daily')
    await flushPromises()
    expect(installService.setRestoreCheck).toHaveBeenCalledWith(true, 'daily')
  })
})
