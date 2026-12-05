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
  Checkbox: { props: ['modelValue'], emits: ['update:modelValue'], template: '<input type="checkbox" :checked="modelValue" @change="$emit(\'update:modelValue\', $event.target.checked)" />' },
} } }

describe('save your backup key step', () => {
  it('keeps Continue disabled until the box is ticked, then confirms', async () => {
    vi.mocked(installService.getBackupKey).mockResolvedValue('AGE-SECRET-KEY-1TEST')
    vi.mocked(installService.confirmBackupKey).mockResolvedValue()
    const wrapper = mount(BackupKeyView, options)
    await flushPromises()

    expect(wrapper.get('[data-test=backup-key]').text()).toBe('AGE-SECRET-KEY-1TEST')
    const button = () => wrapper.findAll('button').find((b) => b.text() === 'Continue')!
    expect(button().attributes('disabled')).toBeDefined()

    await wrapper.get('input[type=checkbox]').setValue(true)
    expect(button().attributes('disabled')).toBeUndefined()
    await button().trigger('click')
    await flushPromises()

    expect(installService.confirmBackupKey).toHaveBeenCalled()
    expect(replace).toHaveBeenCalledWith('/')
  })

  it('leaves at once when there is no key to show', async () => {
    vi.mocked(installService.getBackupKey).mockResolvedValue(null)
    mount(BackupKeyView, options)
    await flushPromises()

    expect(replace).toHaveBeenCalledWith('/')
  })
})
