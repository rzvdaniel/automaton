// @vitest-environment jsdom
import { afterEach, describe, expect, it } from 'vitest'
import { mount } from '@vue/test-utils'
import { nextTick } from 'vue'
import PrimeVue from 'primevue/config'
import InfoButton from './InfoButton.vue'

const mountButton = (text?: string) => mount(InfoButton, { props: { title: 'ADMIN_TOKEN', text, label: 'About ADMIN_TOKEN' }, global: { plugins: [PrimeVue] }, attachTo: document.body })

describe('InfoButton', () => {
  afterEach(() => { document.body.innerHTML = '' })

  it('opens the full text and closes it on a second click', async () => {
    const full = 'Admin panel token. '.repeat(20).trim()
    const wrapper = mountButton(full)
    await wrapper.get('[data-testid="info-button"]').trigger('click')
    await nextTick()
    expect(document.body.textContent).toContain(full)
    await wrapper.get('[data-testid="info-button"]').trigger('click')
    await new Promise((resolve) => setTimeout(resolve, 400))
    expect(document.querySelector('[data-testid="info-popup"]')).toBeNull()
    wrapper.unmount()
  })

  it('shows no button without help', () => {
    const wrapper = mountButton(undefined)
    expect(wrapper.find('[data-testid="info-button"]').exists()).toBe(false)
  })
})
