// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { ref } from 'vue'
import PrimeVue from 'primevue/config'
import { createMemoryHistory, createRouter, RouterView } from 'vue-router'
import LoginView from './LoginView.vue'
import CliAuthorizeView from './CliAuthorizeView.vue'
import ResetPasswordView from './ResetPasswordView.vue'

const mocks = vi.hoisted(() => ({
  getStatus: vi.fn(),
  details: vi.fn(),
  approve: vi.fn(),
  cancel: vi.fn(),
  resetPassword: vi.fn(),
  forgotPassword: vi.fn(),
}))
vi.mock('@/features/install/services/install.service', () => ({ installService: { getStatus: mocks.getStatus } }))
vi.mock('../services/auth.service', () => ({ authService: { resetPassword: mocks.resetPassword, forgotPassword: mocks.forgotPassword } }))
vi.mock('../composables/useAuth', () => ({ useAuth: () => ({
  login: vi.fn(), isLoading: ref(false), error: ref(null), clearError: vi.fn(),
}) }))
vi.mock('../services/cli-authorization.service', () => ({
  getCliAuthorizationDetails: mocks.details,
  approveCliAuthorization: mocks.approve,
  cancelCliAuthorization: mocks.cancel,
}))

async function mountAt(component: object, url: string) {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:p(.*)*', component }],
  })
  await router.push(url)
  await router.isReady()
  const wrapper = mount(RouterView, { global: { plugins: [router, PrimeVue] } })
  await flushPromises()
  return { wrapper, router }
}

describe('sign-in page', () => {
  afterEach(() => vi.clearAllMocks())

  it('shows the headline, labelled fields, the invite hint and the agent note', async () => {
    mocks.getStatus.mockResolvedValue({ installationComplete: true, userSignUp: false })
    const { wrapper } = await mountAt(LoginView, '/login')
    const text = wrapper.text()
    expect(text).toContain('All your AI-built apps, on your server.')
    expect(text).toContain("New here? Ask your server's admin for an invite.")
    expect(text).toContain('Signing in from your AI agent? Approve the code it shows you after signing in.')
    expect(wrapper.find('label[for="email"]').exists()).toBe(true)
    expect(wrapper.find('label[for="password"]').exists()).toBe(true)
    expect(text).toContain('Forgot password?')
    expect(text).not.toContain('Continue with GitHub')
    expect(text).not.toContain('Sign up')
  })
})

describe('agent approval page', () => {
  afterEach(() => vi.clearAllMocks())

  it('shows the code in boxes and approves or denies', async () => {
    mocks.details.mockResolvedValue({
      deviceName: 'e2e-laptop', remoteIp: '10.0.0.1', createdAt: '2026-01-01T00:00:00Z', expiresAt: '', status: 'pending',
    })
    mocks.approve.mockResolvedValue(undefined)
    mocks.cancel.mockResolvedValue(undefined)
    const { wrapper } = await mountAt(CliAuthorizeView, '/cli/authorize?requestId=r1&code=ABCD-1234')
    expect(wrapper.text()).toContain('Let your AI agent in?')
    expect(wrapper.findAll('.cli-code-char').map((c) => c.text()).join('')).toBe('ABCD1234')
    expect(wrapper.find('.cli-code-sep').exists()).toBe(true)
    expect(wrapper.text()).toContain('API Keys')

    const buttons = wrapper.findAll('button')
    const approve = buttons.find((b) => b.text() === 'Approve')!
    await approve.trigger('click')
    await flushPromises()
    expect(mocks.approve).toHaveBeenCalledWith('r1', 'ABCD-1234')
    expect(wrapper.text()).toContain('Automaton CLI is authorized on this device.')

    const deny = (await mountAt(CliAuthorizeView, '/cli/authorize?requestId=r1&code=ABCD-1234')).wrapper
      .findAll('button').find((b) => b.text() === 'Deny')!
    await deny.trigger('click')
    await flushPromises()
    expect(mocks.cancel).toHaveBeenCalledWith('r1', 'ABCD-1234')
  })

  it('names the admin key, the machine, the code and the expiry for a permissions-admin request', async () => {
    mocks.details.mockResolvedValue({
      deviceName: 'e2e-laptop', remoteIp: '10.0.0.1', createdAt: '2026-01-01T00:00:00Z',
      expiresAt: '2026-01-01T00:05:00Z', status: 'pending', scope: 'PermissionsAdmin',
    })
    const { wrapper } = await mountAt(CliAuthorizeView, '/cli/authorize?requestId=r1&code=ABCD-1234')
    const text = wrapper.text()
    expect(text).toContain('admin key for app permissions')
    expect(text).toContain('e2e-laptop')
    expect(text).toContain('Admin: approve app permissions (30 days)')
    expect(text).toContain('Request expires')
    expect(text).toContain('must match your terminal')
    expect(wrapper.findAll('.cli-code-char').map((c) => c.text()).join('')).toBe('ABCD1234')
  })

  it('says so when the link has no code', async () => {
    const { wrapper } = await mountAt(CliAuthorizeView, '/cli/authorize')
    expect(wrapper.text()).toContain('This authorization link is incomplete. Restart automaton login.')
  })
})

describe('reset password page', () => {
  afterEach(() => vi.clearAllMocks())

  async function submitWith(code: string) {
    mocks.resetPassword.mockRejectedValue({ response: { status: 400, data: { code } } })
    mocks.forgotPassword.mockResolvedValue(undefined)
    const { wrapper } = await mountAt(ResetPasswordView, '/reset-password?email=a%40b.com&code=xyz')
    await wrapper.find('#password').setValue('Abcdef-12345')
    await wrapper.find('#confirmPassword').setValue('Abcdef-12345')
    await wrapper.find('form').trigger('submit')
    await flushPromises()
    return wrapper
  }

  it('says a used link was used and offers a new one', async () => {
    const wrapper = await submitWith('reset_link_used')
    expect(wrapper.text()).toContain('This link was already used')
    expect((wrapper.find('#resendEmail').element as HTMLInputElement).value).toBe('a@b.com')
    await wrapper.find('form').trigger('submit')
    await flushPromises()
    expect(mocks.forgotPassword).toHaveBeenCalledWith(expect.objectContaining({ email: 'a@b.com' }))
    expect(wrapper.text()).toContain("If an account with that email exists, we've sent a new reset link.")
  })

  it.each([
    ['after the #', '/reset-password#email=a%2Bb%40b.com&code=xyz&create=true'],
    ['in the query of an older email', '/reset-password?email=a%2Bb%40b.com&code=xyz&create=true'],
  ])('sends the email and code it finds %s', async (_where, link) => {
    mocks.resetPassword.mockResolvedValue(undefined)
    const { wrapper } = await mountAt(ResetPasswordView, link)
    await wrapper.find('#password').setValue('Abcdef-12345')
    await wrapper.find('#confirmPassword').setValue('Abcdef-12345')
    await wrapper.find('form').trigger('submit')
    await flushPromises()
    expect(mocks.resetPassword).toHaveBeenCalledWith({ email: 'a+b@b.com', password: 'Abcdef-12345', code: 'xyz' })
  })

  it('uses the newest link opened in the same tab', async () => {
    mocks.resetPassword.mockRejectedValueOnce({ response: { status: 400, data: { code: 'reset_link_expired' } } })
    const { wrapper, router } = await mountAt(ResetPasswordView, '/reset-password#email=a%40b.com&code=OLD')
    const submit = async () => {
      await wrapper.find('#password').setValue('Abcdef-12345')
      await wrapper.find('#confirmPassword').setValue('Abcdef-12345')
      await wrapper.find('form').trigger('submit')
      await flushPromises()
    }
    await submit()
    expect(wrapper.text()).toContain('This link has expired')
    await router.push('/reset-password#email=c%40d.com&code=NEW')
    await flushPromises()
    await submit()
    expect(mocks.resetPassword).toHaveBeenLastCalledWith({ email: 'c@d.com', password: 'Abcdef-12345', code: 'NEW' })
  })

  it('says an old link has expired', async () => {
    const wrapper = await submitWith('reset_link_expired')
    expect(wrapper.text()).toContain('This link has expired')
  })

  it('shows the server password rule next to the field and keeps the form', async () => {
    mocks.resetPassword.mockRejectedValue({ response: { status: 400, data: { message: 'Passwords must have at least one non alphanumeric character.' } } })
    const { wrapper } = await mountAt(ResetPasswordView, '/reset-password?email=a%40b.com&code=xyz')
    await wrapper.find('#password').setValue('Abcdef-12345')
    await wrapper.find('#confirmPassword').setValue('Abcdef-12345')
    await wrapper.find('form').trigger('submit')
    await flushPromises()
    expect(wrapper.text()).toContain('non alphanumeric')
    expect(wrapper.text()).not.toContain('Invalid or expired reset link')
    expect(wrapper.find('#password').exists()).toBe(true)
  })
})
