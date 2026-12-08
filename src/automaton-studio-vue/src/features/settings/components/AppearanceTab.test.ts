// @vitest-environment jsdom
import { describe, expect, it, vi } from 'vitest'
import { mount } from '@vue/test-utils'
import { ref } from 'vue'
import AppearanceTab from './AppearanceTab.vue'

const s = vi.hoisted(() => ({ setTheme: vi.fn(), setFontSize: vi.fn() }))
vi.mock('@/shared/composables/useUserSettings', () => ({
  useUserSettings: () => ({
    theme: ref('light'), fontSize: ref(14), isLoading: ref(false), isSaving: ref(false),
    setTheme: s.setTheme, setFontSize: s.setFontSize,
  }),
}))
vi.mock('primevue/usetoast', () => ({ useToast: () => ({ add: vi.fn() }) }))

const SelectButton = { name: 'SelectButton', template: '<div />' }
const InputNumber = { name: 'InputNumber', template: '<div />' }
const build = () => mount(AppearanceTab, { global: { stubs: { SelectButton, InputNumber } } })

describe('Appearance tab', () => {
  it('saves a changed theme', async () => {
    const w = build()
    w.findComponent({ name: 'SelectButton' }).vm.$emit('update:model-value', 'dark')
    expect(s.setTheme).toHaveBeenCalledWith('dark')
  })

  it('saves a changed font size, and ignores out-of-range or unchanged values', async () => {
    const w = build()
    const n = w.findComponent({ name: 'InputNumber' })
    n.vm.$emit('update:model-value', 18)
    n.vm.$emit('update:model-value', 30)
    n.vm.$emit('update:model-value', 14)
    expect(s.setFontSize).toHaveBeenCalledTimes(1)
    expect(s.setFontSize).toHaveBeenCalledWith(18)
  })
})
