// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import BackupAlertsSetting from './BackupAlertsSetting.vue'
import { installService } from '../services/install.service'

vi.mock('../services/install.service', () => ({ installService: { getBackupAlerts: vi.fn(), setBackupAlerts: vi.fn(), getBackupAlertAddresses: vi.fn(), setBackupAlertAddresses: vi.fn(), sendBackupTestAlert: vi.fn() } }))

async function mountWith(enabled: boolean) {
  vi.mocked(installService.getBackupAlerts).mockResolvedValue(enabled)
  vi.mocked(installService.getBackupAlertAddresses).mockResolvedValue({ webhookSet: false, checkInSet: true, offSiteVerifiedAt: '2026-12-11T10:00:00Z' })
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

  it('saves the addresses, never shows them back, and sends a test alert', async () => {
    vi.mocked(installService.setBackupAlertAddresses).mockResolvedValue()
    vi.mocked(installService.sendBackupTestAlert).mockResolvedValue()
    const w = await mountWith(true)
    expect(w.get('[data-test=alerts-checkin]').attributes('placeholder')).toContain('Saved')
    expect(w.get('[data-test=alerts-verified]').text()).toContain('last verified')
    await w.get('[data-test=alerts-webhook]').setValue('https://hooks.example.test/x')
    await w.get('[data-test=alerts-save]').trigger('click')
    await flushPromises()
    expect(installService.setBackupAlertAddresses).toHaveBeenCalledWith({ webhook: 'https://hooks.example.test/x', checkIn: undefined })
    expect((w.get('[data-test=alerts-webhook]').element as HTMLInputElement).value).toBe('')
    await w.get('[data-test=alerts-test]').trigger('click')
    await flushPromises()
    expect(installService.sendBackupTestAlert).toHaveBeenCalled()
    expect(w.get('[data-test=alerts-note]').text()).toContain('Test alert sent')
  })

  it('removes a saved address', async () => {
    vi.mocked(installService.setBackupAlertAddresses).mockResolvedValue()
    const w = await mountWith(true)
    await w.get('[data-test=alerts-checkin-remove]').trigger('click')
    await flushPromises()
    expect(installService.setBackupAlertAddresses).toHaveBeenCalledWith({ checkIn: '' })
  })
})
