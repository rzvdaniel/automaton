// @vitest-environment jsdom
import { mount, flushPromises } from '@vue/test-utils'
import { describe, expect, it, vi } from 'vitest'
import BackupKeyView from './BackupKeyView.vue'
import { installService } from '../services/install.service'

const replace = vi.fn()
vi.mock('vue-router', () => ({ useRouter: () => ({ replace }), useRoute: () => ({ query: {} }) }))
vi.mock('../services/install.service', () => ({
  installService: { getBackupKey: vi.fn(), confirmBackupKey: vi.fn() },
}))
const options = { global: { stubs: {
  Card: { template: '<section><slot name="content" /></section>' },
  Button: { props: ['label', 'disabled'], template: '<button :disabled="disabled">{{ label }}</button>' },
  Message: { template: '<div><slot /></div>' },
} } }

describe('save your backup key step', () => {
  it('confirms only after the pasted key is accepted', async () => {
    vi.mocked(installService.getBackupKey).mockResolvedValue('AGE-SECRET-KEY-1TEST')
    vi.mocked(installService.confirmBackupKey).mockRejectedValueOnce(Object.assign(new Error('bad'), { isAxiosError: true, response: { status: 400 } }))
    vi.mocked(installService.confirmBackupKey).mockResolvedValueOnce()
    const wrapper = mount(BackupKeyView, options)
    await flushPromises()

    expect(wrapper.get('[data-test=backup-key]').text()).toBe('AGE-SECRET-KEY-1TEST')
    expect(wrapper.get('[data-test=key-state]').text()).toContain('Waiting for you to paste')
    const button = () => wrapper.get('[data-test=check-key]')
    expect(button().attributes('disabled')).toBeDefined()

    await wrapper.get('[data-test=pasted-key]').setValue('AGE-SECRET-KEY-1WRONG')
    await button().trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-test=key-state]').text()).toContain('This is not the backup key')
    expect(replace).not.toHaveBeenCalled()

    await wrapper.get('[data-test=pasted-key]').setValue('AGE-SECRET-KEY-1TEST')
    await button().trigger('click')
    await flushPromises()
    expect(installService.confirmBackupKey).toHaveBeenLastCalledWith('AGE-SECRET-KEY-1TEST')
    expect(replace).toHaveBeenCalledWith('/')
  })

  it('leaves at once when there is no key to show', async () => {
    vi.mocked(installService.getBackupKey).mockResolvedValue(null)
    mount(BackupKeyView, options)
    await flushPromises()

    expect(replace).toHaveBeenCalledWith('/')
  })
})
