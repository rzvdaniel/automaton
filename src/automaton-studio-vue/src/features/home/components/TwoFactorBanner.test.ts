// @vitest-environment jsdom
import { describe, expect, it, vi } from 'vitest'
import { mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import TwoFactorBanner from './TwoFactorBanner.vue'

vi.mock('vue-router', () => ({
  RouterLink: { props: ['to'], template: '<a :href="to"><slot :href="to" /></a>' },
}))

const build = (isAdmin = false) => mount(TwoFactorBanner, { props: { isAdmin }, global: { plugins: [PrimeVue] } })

describe('two-factor card', () => {
  it('is an ordinary Needs-you card without administrator text for users', () => {
    const w = build()
    expect(w.get('[data-testid=two-factor-banner]').classes()).toContain('need')
    expect(w.find('[data-testid=two-factor-banner-admin]').exists()).toBe(false)
  })

  it('adds the administrator text for administrators', () => {
    expect(build(true).get('[data-testid=two-factor-banner-admin]').text()).toContain('restore, deploy and delete')
  })

  it('links Set up to the Account tab', () => {
    expect(build().get('[data-testid=two-factor-banner-setup]').attributes('href')).toBe('/settings#account')
  })

  it('emits dismiss', async () => {
    const w = build()
    await w.get('[data-testid=two-factor-banner-dismiss]').trigger('click')
    expect(w.emitted('dismiss')).toHaveLength(1)
  })
})
