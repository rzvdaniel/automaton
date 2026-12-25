// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import CompanySignInSettings from './CompanySignInSettings.vue'

const mocks = vi.hoisted(() => ({ state: vi.fn(), save: vi.fn(), startTest: vi.fn(), turnOff: vi.fn(), setRequire: vi.fn(), goTo: vi.fn() }))
vi.mock('../services/companySignIn.service', () => ({
  companySignInService: { state: mocks.state, save: mocks.save, startTest: mocks.startTest, turnOff: mocks.turnOff, setRequire: mocks.setRequire },
  goTo: mocks.goTo,
}))

const row = (over: object = {}) => ({
  provider: 'Microsoft', tenantOrDomain: 'tenant-1', clientId: 'client-1', secretIsSet: true, requireForEveryone: false,
  updatedAt: '2026-12-25T10:00:00', lastTestAt: null, lastTestPassed: null, lastTestError: null, peopleToUnlink: 0, ...over,
})

const redirects = {
  signInRedirectUrl: 'https://api.example.com/api/Account/company/callback',
  testRedirectUrl: 'https://api.example.com/api/Account/company/test/callback',
}

async function open(state: object | null) {
  mocks.state.mockResolvedValue(state && { ...redirects, ...state })
  const wrapper = mount(CompanySignInSettings, { global: { plugins: [PrimeVue] } })
  await flushPromises()
  return wrapper
}

describe('company sign-in settings', () => {
  afterEach(() => vi.clearAllMocks())

  it('is empty and off before anything is saved', async () => {
    const wrapper = await open({ working: null, waiting: null })
    expect(wrapper.get('[data-testid="company-state"]').text()).toBe('Off')
    expect(wrapper.find('[data-testid="test"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="turn-off"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="save"]').attributes('disabled')).toBeDefined()
  })

  it('shows the working settings, the last test and the require switch', async () => {
    const writeText = vi.fn()
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true })
    const wrapper = await open({ working: row({ lastTestAt: '2026-12-25T10:12:00', lastTestPassed: true }), waiting: null })
    expect(wrapper.get('[data-testid="company-state"]').text()).toBe('On')
    expect((wrapper.get('#company-tenant').element as HTMLInputElement).value).toBe('tenant-1')
    expect(wrapper.get('[data-testid="last-test"]').text()).toContain('passed')
        expect(wrapper.get('[data-testid="redirect-url-signin"]').text()).toBe('https://api.example.com/api/Account/company/callback')
    expect(wrapper.get('[data-testid="redirect-url-test"]').text()).toBe('https://api.example.com/api/Account/company/test/callback')
    await wrapper.get('[data-testid="copy-redirect-test"]').trigger('click')
    expect(writeText).toHaveBeenCalledWith('https://api.example.com/api/Account/company/test/callback')
    await wrapper.get('[data-testid="require"]').setValue(true)
    expect(mocks.setRequire).toHaveBeenCalledWith(true)
  })

  it('saves the form and then waits for a test', async () => {
    const wrapper = await open({ working: null, waiting: null })
    await wrapper.get('#company-tenant').setValue('tenant-2')
    await wrapper.get('#company-client').setValue('client-2')
    await wrapper.get('#company-secret').setValue('secret-2')
    mocks.state.mockResolvedValue({ working: null, waiting: row({ tenantOrDomain: 'tenant-2' }) })
    await wrapper.get('[data-testid="save"]').trigger('click')
    await flushPromises()
    expect(mocks.save).toHaveBeenCalledWith({ provider: 'Microsoft', tenantOrDomain: 'tenant-2', clientId: 'client-2', clientSecret: 'secret-2' })
    expect(wrapper.get('[data-testid="company-state"]').text()).toBe('Waiting for a test')
    mocks.startTest.mockResolvedValue('/api/Account/company/test/start?ticket=x')
    await wrapper.get('[data-testid="test"]').trigger('click')
    await flushPromises()
    expect(mocks.goTo).toHaveBeenCalledWith('/api/Account/company/test/start?ticket=x')
  })

  it('shows why a test failed and offers another', async () => {
    const wrapper = await open({ working: null, waiting: row({ lastTestPassed: false, lastTestError: 'tenant ID not found' }) })
    expect(wrapper.get('[data-testid="test-failed"]').text()).toContain('tenant ID not found')
    expect(wrapper.get('[data-testid="test"]').text()).toBe('Test again')
  })

  it('says how many people a changed company will unlink before the test', async () => {
    const wrapper = await open({ working: row(), waiting: row({ tenantOrDomain: 'tenant-2', peopleToUnlink: 3 }) })
    expect(wrapper.get('[data-testid="unlink-warning"]').text()).toContain('unlink 3 people')
    expect(wrapper.get('[data-testid="test"]').text()).toBe('Test and unlink 3')
  })

  it('warns that old passwords work again before turning off', async () => {
    const wrapper = await open({ working: row(), waiting: null })
    expect(wrapper.find('[data-testid="turn-off-confirm"]').exists()).toBe(false)
    await wrapper.get('[data-testid="turn-off"]').trigger('click')
    expect(wrapper.get('[data-testid="turn-off-confirm"]').text()).toContain('old Automaton passwords again')
    expect(mocks.turnOff).not.toHaveBeenCalled()
    mocks.state.mockResolvedValue({ working: null, waiting: null })
    await wrapper.get('[data-testid="confirm-turn-off"]').trigger('click')
    await flushPromises()
    expect(mocks.turnOff).toHaveBeenCalledOnce()
    expect(wrapper.get('[data-testid="company-state"]').text()).toBe('Off')
  })
})
