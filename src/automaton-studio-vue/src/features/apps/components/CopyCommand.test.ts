// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { mount } from '@vue/test-utils'
import CopyCommand from './CopyCommand.vue'

const writeText = vi.fn()

describe('CopyCommand', () => {
  beforeEach(() => {
    writeText.mockResolvedValue(undefined)
    Object.defineProperty(navigator, 'clipboard', {
      configurable: true,
      value: { writeText },
    })
  })

  afterEach(() => vi.clearAllMocks())

  it('renders and copies the exact command with accessible feedback', async () => {
    const wrapper = mount(CopyCommand, { props: { command: 'automaton deploy live' } })

    expect(wrapper.get('code').text()).toBe('automaton deploy live')
    expect(wrapper.get('button').text()).toContain('Click to copy')
    await wrapper.get('button').trigger('click')

    expect(writeText).toHaveBeenCalledWith('automaton deploy live')
    expect(wrapper.get('button').text()).toContain('Copied')
    expect(wrapper.get('[role="status"]').text()).toBe('Copied')
  })

  it('reports a clipboard failure instead of claiming the command was copied', async () => {
    writeText.mockRejectedValue(new Error('clipboard unavailable'))
    const wrapper = mount(CopyCommand, { props: { command: 'automaton deploy' } })

    await wrapper.get('button').trigger('click')

    expect(wrapper.get('button').text()).toContain('Copy failed')
    expect(wrapper.get('[role="status"]').text()).toBe('Copy failed')
  })

  it('returns to the idle label after 2 seconds', async () => {
    vi.useFakeTimers()
    const wrapper = mount(CopyCommand, { props: { command: 'x' } })
    await wrapper.get('button').trigger('click')
    await vi.advanceTimersByTimeAsync(2000)
    expect(wrapper.get('button').text()).toContain('Click to copy')
    vi.useRealTimers()
  })

  it('does not copy after a drag, then copies a plain click while text is still selected', async () => {
    vi.spyOn(window, 'getSelection').mockReturnValue({ toString: () => 'automaton' } as Selection)
    const wrapper = mount(CopyCommand, { props: { command: 'automaton deploy' } })
    const button = wrapper.get('button')

    button.element.dispatchEvent(new MouseEvent('pointerdown', { clientX: 10, clientY: 10, bubbles: true }))
    button.element.dispatchEvent(new MouseEvent('pointermove', { clientX: 60, clientY: 10, bubbles: true }))
    await button.trigger('click')
    expect(writeText).not.toHaveBeenCalled()
    expect(button.text()).toContain('Click to copy')

    button.element.dispatchEvent(new MouseEvent('pointerdown', { clientX: 30, clientY: 10, bubbles: true }))
    await button.trigger('click')
    expect(writeText).toHaveBeenCalledWith('automaton deploy')
    expect(button.text()).toContain('Copied')
    vi.restoreAllMocks()
  })
})
