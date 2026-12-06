// @vitest-environment jsdom
import { describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import BackupKeyPaste from './BackupKeyPaste.vue'

const stubs = {
  Button: { props: ['label', 'disabled'], template: '<button :disabled="disabled">{{ label }}</button>' },
  Message: { template: '<div><slot /></div>' },
}
const rejection = Object.assign(new Error('bad'), { isAxiosError: true, response: { status: 400 } })

describe('BackupKeyPaste', () => {
  it('waits for a paste, then shows accepted or rejected', async () => {
    const run = vi.fn().mockRejectedValueOnce(rejection).mockResolvedValueOnce(undefined)
    const wrapper = mount(BackupKeyPaste, { props: { actionLabel: 'Test my key', run }, global: { stubs } })

    expect(wrapper.get('[data-test=key-state]').text()).toContain('Waiting for you to paste')
    expect(wrapper.get('[data-test=check-key]').attributes('disabled')).toBeDefined()

    await wrapper.get('[data-test=pasted-key]').setValue('  wrong  ')
    await wrapper.get('[data-test=check-key]').trigger('click')
    await flushPromises()
    expect(run).toHaveBeenCalledWith('wrong')
    expect(wrapper.get('[data-test=key-state]').text()).toContain('This is not the backup key')

    await wrapper.get('[data-test=pasted-key]').setValue('right')
    await wrapper.get('[data-test=check-key]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-test=key-state]').text()).toContain('Key accepted')
    expect(wrapper.emitted('accepted')).toHaveLength(1)
  })
})
