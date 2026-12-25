// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { ref } from 'vue'
import PrimeVue from 'primevue/config'
import { createMemoryHistory, createRouter, RouterView } from 'vue-router'
import LoginView from './LoginView.vue'

const mocks = vi.hoisted(() => ({ getStatus: vi.fn(), publicInfo: vi.fn(), goTo: vi.fn(), companySignIn: vi.fn() }))
vi.mock('@/features/install/services/install.service', () => ({ installService: { getStatus: mocks.getStatus } }))
vi.mock('@/features/company-sign-in/services/companySignIn.service', () => ({
  companySignInService: { publicInfo: mocks.publicInfo },
  goTo: mocks.goTo,
  providerName: (p: string) => (p === 'Google' ? 'Google' : 'Microsoft'),
}))
vi.mock('../composables/useAuth', () => ({ useAuth: () => ({
  login: vi.fn(), companySignIn: mocks.companySignIn, isLoading: ref(false), error: ref(null), clearError: vi.fn(),
}) }))

async function open(url: string) {
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: LoginView }] })
  await router.push(url)
  await router.isReady()
  const wrapper = mount(RouterView, { global: { plugins: [router, PrimeVue] } })
  await flushPromises()
  return wrapper
}

describe('sign-in page with company sign-in', () => {
  afterEach(() => vi.clearAllMocks())

  it('shows no company button without a provider', async () => {
    mocks.getStatus.mockResolvedValue({ installationComplete: true, userSignUp: false })
    mocks.publicInfo.mockResolvedValue(null)
    const wrapper = await open('/login')
    expect(wrapper.find('[data-testid="company-sign-in"]').exists()).toBe(false)
    expect(wrapper.find('form').exists()).toBe(true)
  })

  it('names the provider on the button and keeps the password form', async () => {
    mocks.getStatus.mockResolvedValue({ installationComplete: true, userSignUp: false })
    mocks.publicInfo.mockResolvedValue({ provider: 'Microsoft', required: false })
    const wrapper = await open('/login')
    const button = wrapper.find('[data-testid="company-sign-in"]')
    expect(button.text()).toBe('Sign in with Microsoft')
    expect(wrapper.find('form').exists()).toBe(true)
    await button.trigger('click')
    expect(mocks.goTo).toHaveBeenCalledWith('/api/Account/company/start')
  })

  it('hides the password form when company sign-in is required, except at ?password=1', async () => {
    mocks.getStatus.mockResolvedValue({ installationComplete: true, userSignUp: false })
    mocks.publicInfo.mockResolvedValue({ provider: 'Google', required: true })
    const required = await open('/login')
    expect(required.find('[data-testid="company-sign-in"]').text()).toBe('Sign in with Google')
    expect(required.find('form').exists()).toBe(false)

    const administrator = await open('/login?password=1')
    expect(administrator.find('form').exists()).toBe(true)
  })

  it('finishes the sign-in when the callback returns a ticket', async () => {
    mocks.getStatus.mockResolvedValue({ installationComplete: true, userSignUp: false })
    mocks.publicInfo.mockResolvedValue({ provider: 'Microsoft', required: false })
    await open('/login?company=ticket')
    expect(mocks.companySignIn).toHaveBeenCalledWith('/')
  })

  it('shows the same refusal whatever the reason', async () => {
    mocks.getStatus.mockResolvedValue({ installationComplete: true, userSignUp: false })
    mocks.publicInfo.mockResolvedValue({ provider: 'Microsoft', required: false })
    const wrapper = await open('/login?company=refused')
    expect(wrapper.text()).toContain('You cannot sign in with company sign-in. Ask your administrator.')
  })
})
