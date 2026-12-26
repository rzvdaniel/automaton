// @vitest-environment jsdom
import { mount, flushPromises } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import BackupKeyStep from './BackupKeyStep.vue'
import { installService } from '../services/install.service'

vi.mock('../services/install.service', () => ({
  installService: { isBackupKeyPending: vi.fn(), getBackupKey: vi.fn(), confirmBackupKey: vi.fn() },
}))
const options = { global: { stubs: {
  Card: { template: '<section><slot name="content" /></section>' },
  Button: { props: ['label', 'disabled'], template: '<button :disabled="disabled">{{ label }}</button>' },
  Message: { template: '<div><slot /></div>' },
} } }

describe('save your backup key step', () => {
  beforeEach(() => { vi.mocked(installService.isBackupKeyPending).mockResolvedValue(true) })
  it('confirms only after the pasted key is accepted', async () => {
    vi.mocked(installService.getBackupKey).mockResolvedValue('AGE-SECRET-KEY-1TEST')
    vi.mocked(installService.confirmBackupKey).mockRejectedValueOnce(Object.assign(new Error('bad'), { isAxiosError: true, response: { status: 400 } }))
    vi.mocked(installService.confirmBackupKey).mockResolvedValueOnce()
    const wrapper = mount(BackupKeyStep, options)
    await flushPromises()

    expect(wrapper.get('[data-test=backup-key]').text()).toBe('AGE-SECRET-KEY-1TEST')
    expect(wrapper.get('[data-test=key-state]').text()).toContain('Waiting for you to paste')
    const button = () => wrapper.get('[data-test=check-key]')
    expect(button().attributes('disabled')).toBeDefined()

    await wrapper.get('[data-test=pasted-key]').setValue('AGE-SECRET-KEY-1WRONG')
    await button().trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-test=key-state]').text()).toContain('This is not the backup key')
    expect(wrapper.emitted('accepted')).toBeUndefined()

    await wrapper.get('[data-test=pasted-key]').setValue('AGE-SECRET-KEY-1TEST')
    await button().trigger('click')
    await flushPromises()
    expect(installService.confirmBackupKey).toHaveBeenLastCalledWith('AGE-SECRET-KEY-1TEST')
    expect(wrapper.emitted('accepted')).toHaveLength(1)
  })

  it('says the key is gone when none is left', async () => {
    vi.mocked(installService.getBackupKey).mockResolvedValue(null)
    const wrapper = mount(BackupKeyStep, options)
    await flushPromises()

    expect(wrapper.find('[data-test=backup-key]').exists()).toBe(false)
    expect(wrapper.get('[data-test=backup-key-gone]').text()).toContain('first system administrator')
  })

  it('says the key was saved when the step is done', async () => {
    vi.mocked(installService.getBackupKey).mockResolvedValue(null)
    const wrapper = mount(BackupKeyStep, { ...options, props: { done: true } })
    await flushPromises()

    expect(wrapper.get('[data-test=backup-key-saved]').text()).toContain('deleted its copy')
  })
})
