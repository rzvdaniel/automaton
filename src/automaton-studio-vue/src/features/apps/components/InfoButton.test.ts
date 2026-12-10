// @vitest-environment jsdom
import { afterEach, describe, expect, it } from 'vitest'
import { mount } from '@vue/test-utils'
import { defineComponent, ref } from 'vue'
import PrimeVue from 'primevue/config'
import InfoButton from './InfoButton.vue'
import InfoPopover from './InfoPopover.vue'

const full = 'Admin panel token. '.repeat(20).trim()
const Host = defineComponent({
  components: { InfoButton, InfoPopover },
  props: { text: { type: String, default: undefined } },
  setup: () => ({ popover: ref<InstanceType<typeof InfoPopover> | null>(null) }),
  template: `<InfoButton title="ADMIN_TOKEN" :text="text" label="About ADMIN_TOKEN" @open="popover.toggle($event)" />
    <InfoButton title="DOMAIN" :text="text && 'Full address.'" label="About DOMAIN" @open="popover.toggle($event)" />
    <InfoPopover ref="popover" />`,
})

const mountHost = (text?: string) => mount(Host, { props: { text }, global: { plugins: [PrimeVue], stubs: { transition: false } }, attachTo: document.body })
const settle = () => new Promise((resolve) => setTimeout(resolve, 400))
const popups = () => [...document.querySelectorAll('[data-testid="info-popup"]')]

describe('InfoButton', () => {
  afterEach(() => { document.body.innerHTML = '' })

  it('opens the full text and closes it on a second click', async () => {
    const wrapper = mountHost(full)
    const button = wrapper.get('[aria-label="About ADMIN_TOKEN"]')
    await button.trigger('click')
    await settle()
    expect(popups()[0]!.textContent).toContain(full)
    await button.trigger('click')
    await settle()
    expect(popups()).toHaveLength(0)
    wrapper.unmount()
  })

  it('keeps one popup open when another button is clicked, and closes it with the close button', async () => {
    const wrapper = mountHost(full)
    await wrapper.get('[aria-label="About ADMIN_TOKEN"]').trigger('click')
    await settle()
    await wrapper.get('[aria-label="About DOMAIN"]').trigger('click')
    await settle()
    expect(popups()).toHaveLength(1)
    expect(popups()[0]!.textContent).toContain('Full address.')
    document.querySelector<HTMLElement>('[aria-label="Close"]')!.click()
    await settle()
    expect(popups()).toHaveLength(0)
    wrapper.unmount()
  })

  it('shows no button without help', () => {
    const wrapper = mountHost(undefined)
    expect(wrapper.find('[data-testid="info-button"]').exists()).toBe(false)
  })
})
