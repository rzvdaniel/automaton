// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import CompanyAccountSection from './CompanyAccountSection.vue'

const mocks = vi.hoisted(() => ({ linkStatus: vi.fn(), requestLink: vi.fn(), goTo: vi.fn(), twoFactorEnabled: vi.fn() }))
vi.mock('../services/companySignIn.service', () => ({
  companySignInService: { linkStatus: mocks.linkStatus, requestLink: mocks.requestLink },
  goTo: mocks.goTo,
  companyUnavailable: 'Company sign-in is not available right now. Try again later.',
}))
vi.mock('@/features/auth/services/auth.service', () => ({ authService: { twoFactorEnabled: mocks.twoFactorEnabled } }))

async function open(status: object | null) {
  mocks.linkStatus.mockResolvedValue(status)
  const wrapper = mount(CompanyAccountSection, { global: { plugins: [PrimeVue] } })
  await flushPromises()
  return wrapper
}

describe('work account on the account page', () => {
  afterEach(() => vi.clearAllMocks())

  it('shows nothing while company sign-in is not available', async () => {
    const wrapper = await open(null)
    expect(wrapper.find('[data-testid="company-account"]').exists()).toBe(false)
  })

  it('connects the work account', async () => {
    mocks.twoFactorEnabled.mockResolvedValue(false)
    mocks.requestLink.mockResolvedValue('/api/Account/company/link/start?ticket=t')
    const wrapper = await open({ linked: false, passwordAllowed: false })
    await wrapper.get('[data-testid="connect"]').trigger('click')
    await flushPromises()
    expect(mocks.requestLink).toHaveBeenCalledWith(undefined)
    expect(mocks.goTo).toHaveBeenCalledWith('/api/Account/company/link/start?ticket=t')
  })

  it('asks for a two-factor code first when it is on', async () => {
    mocks.twoFactorEnabled.mockResolvedValue(true)
    mocks.requestLink.mockResolvedValue('/start')
    const wrapper = await open({ linked: false, passwordAllowed: false })
    expect(wrapper.get('[data-testid="connect"]').attributes('disabled')).toBeDefined()
    await wrapper.get('[data-testid="link-code"]').setValue('123456')
    await wrapper.get('[data-testid="connect"]').trigger('click')
    await flushPromises()
    expect(mocks.requestLink).toHaveBeenCalledWith('123456')
  })

  it('says the account is connected and offers no button', async () => {
    const wrapper = await open({ linked: true, passwordAllowed: false })
    expect(wrapper.get('[data-testid="company-linked"]').text()).toContain('Connected')
    expect(wrapper.find('[data-testid="connect"]').exists()).toBe(false)
  })
})
