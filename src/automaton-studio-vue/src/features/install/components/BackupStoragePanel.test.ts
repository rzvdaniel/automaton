// @vitest-environment jsdom
import { describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import BackupStoragePanel from './BackupStoragePanel.vue'
import { installService } from '../services/install.service'

vi.mock('../services/install.service', () => ({ installService: { getBackupStorage: vi.fn(), saveBackupStorage: vi.fn(), setBackupSchedule: vi.fn() } }))

const empty = { configured: false, endpoint: null, bucket: null, region: null, accessKeySet: false, secretKeySet: false, keep: 14 }

describe('BackupStoragePanel', () => {
  it('cannot save the storage when the stored settings did not load', async () => {
    vi.mocked(installService.getBackupStorage).mockRejectedValueOnce(new Error('down'))
    const wrapper = mount(BackupStoragePanel, { props: { keep: 7, nightlyTime: null, scheduleAvailable: true }, global: { plugins: [PrimeVue] } })
    await flushPromises()
    expect(wrapper.get('[data-test=storage-save]').attributes('disabled')).toBeDefined()
  })

  it('offers the documented 03:00 when the server reports no nightly time', async () => {
    vi.mocked(installService.getBackupStorage).mockResolvedValue(empty)
    const wrapper = mount(BackupStoragePanel, { props: { keep: 7, nightlyTime: null, scheduleAvailable: true }, global: { plugins: [PrimeVue] } })
    await flushPromises()
    expect((wrapper.get('[data-test=schedule-time]').element as HTMLInputElement).value).toBe('03:00')
  })

  it('saves the storage and the schedule, and names the shared key risk', async () => {
    vi.mocked(installService.getBackupStorage).mockResolvedValue(empty)
    const wrapper = mount(BackupStoragePanel, { props: { keep: 7, nightlyTime: '04:00', scheduleAvailable: true }, global: { plugins: [PrimeVue] } })
    await flushPromises()
    expect(wrapper.text()).toContain('All machines share this one storage key')

    await wrapper.get('[data-test=storage-endpoint]').setValue('https://s3.example')
    await wrapper.get('[data-test=storage-bucket]').setValue('b')
    await wrapper.get('[data-test=storage-region]').setValue('auto')
    await wrapper.get('[data-test=storage-access]').setValue('AK')
    await wrapper.get('[data-test=storage-secret]').setValue('SK')
    await wrapper.get('[data-test=storage-save]').trigger('click')
    await flushPromises()
    expect(installService.saveBackupStorage).toHaveBeenCalledWith({ endpoint: 'https://s3.example', bucket: 'b', region: 'auto', accessKey: 'AK', secretKey: 'SK', keep: 14 })
    expect(wrapper.get('[data-test=storage-message]').text()).toBe('Storage saved.')

    await wrapper.get('[data-test=schedule-time]').setValue('03:30')
    await wrapper.get('[data-test=schedule-save]').trigger('click')
    await flushPromises()
    expect(installService.setBackupSchedule).toHaveBeenCalledWith(7, '03:30')
  })
})
