// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import BackupAlertsSetting from './BackupAlertsSetting.vue'
import { installService } from '../services/install.service'

vi.mock('../services/install.service', () => ({ installService: { getBackupAlerts: vi.fn(), setBackupAlerts: vi.fn() } }))

async function mountWith(enabled: boolean) {
  vi.mocked(installService.getBackupAlerts).mockResolvedValue(enabled)
  const wrapper = mount(BackupAlertsSetting, { global: { plugins: [PrimeVue] } })
  await flushPromises()
  return wrapper
}

describe('BackupAlertsSetting', () => {
  beforeEach(() => { vi.mocked(installService.getBackupAlerts).mockReset(); vi.mocked(installService.setBackupAlerts).mockReset() })

  it('shows the setting on by default and saves turning it off', async () => {
    const w = await mountWith(true)
    expect(w.get('[data-test=backup-alerts]').text()).toContain('On')
    await w.findComponent({ name: 'ToggleSwitch' }).vm.$emit('update:modelValue', false)
    await flushPromises()
    expect(installService.setBackupAlerts).toHaveBeenCalledWith(false)
    expect(w.get('[data-test=backup-alerts]').text()).toContain('Off')
  })

  it('stays hidden when the setting cannot be read', async () => {
    vi.mocked(installService.getBackupAlerts).mockRejectedValue(new Error('403'))
    const w = mount(BackupAlertsSetting, { global: { plugins: [PrimeVue] } })
    await flushPromises()
    expect(w.find('[data-test=backup-alerts]').exists()).toBe(false)
  })
})
