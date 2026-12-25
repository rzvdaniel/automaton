// @vitest-environment jsdom
import { flushPromises, mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import ConfirmationService from 'primevue/confirmationservice'
import ToastService from 'primevue/toastservice'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import AdminUserDetailView from './AdminUserDetailView.vue'

const mocks = vi.hoisted(() => ({ getUser: vi.fn(), userStatus: vi.fn(), setPasswordAllowed: vi.fn(), unlink: vi.fn() }))
vi.mock('vue-router', () => ({ useRoute: () => ({ params: { userId: 'u1' } }), useRouter: () => ({ push: vi.fn() }) }))
vi.mock('../services/adminUsersService', () => ({ adminUsersService: { getUser: mocks.getUser } }))
vi.mock('@/features/company-sign-in/services/companySignIn.service', () => ({
  companySignInService: { userStatus: mocks.userStatus, setPasswordAllowed: mocks.setPasswordAllowed, unlink: mocks.unlink },
}))
vi.mock('@/features/auth/stores/auth.store', () => ({ useAuthStore: () => ({ userId: 'admin-1', user: { roles: ['SysAdmin'] } }) }))

const person = {
  id: 'u1', name: 'Dana', email: 'dana@example.com', roles: [], isLocked: false, emailConfirmed: true,
  appCount: 0, publishedAppCount: 0, privateAppCount: 0,
}

async function open(status: object | null) {
  mocks.getUser.mockResolvedValue(person)
  mocks.userStatus.mockResolvedValue(status)
  const wrapper = mount(AdminUserDetailView, { global: { plugins: [PrimeVue, ToastService, ConfirmationService], stubs: { Dialog: true, PageHead: true } } })
  await flushPromises()
  return wrapper
}

describe('AdminUserDetailView company sign-in', () => {
  beforeEach(() => vi.clearAllMocks())

  it('shows nothing for a person who is not linked', async () => {
    const wrapper = await open({ linked: false, passwordAllowed: false })
    expect(wrapper.find('[data-testid="password-sign-in"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="unlink-company"]').exists()).toBe(false)
  })

  it('shows password sign-in off, and allows it again', async () => {
    const wrapper = await open({ linked: true, passwordAllowed: false })
    expect(wrapper.get('[data-testid="password-sign-in"]').text()).toBe('Off')
    mocks.userStatus.mockResolvedValue({ linked: true, passwordAllowed: true })
    await wrapper.get('[data-testid="allow-password"]').trigger('click')
    await flushPromises()
    expect(mocks.setPasswordAllowed).toHaveBeenCalledWith('u1', true)
    expect(wrapper.get('[data-testid="password-sign-in"]').text()).toBe('On')
    expect(wrapper.find('[data-testid="allow-password"]').exists()).toBe(false)
  })

  it('turns password sign-in off for a person who was allowed it', async () => {
    const wrapper = await open({ linked: true, passwordAllowed: true })
    expect(wrapper.find('[data-testid="allow-password"]').exists()).toBe(false)
    mocks.userStatus.mockResolvedValue({ linked: true, passwordAllowed: false })
    await wrapper.get('[data-testid="withdraw-password"]').trigger('click')
    await flushPromises()
    expect(mocks.setPasswordAllowed).toHaveBeenCalledWith('u1', false)
    expect(wrapper.get('[data-testid="password-sign-in"]').text()).toBe('Off')
    expect(wrapper.find('[data-testid="withdraw-password"]').exists()).toBe(false)
  })

  it('unlinks a person', async () => {
    const wrapper = await open({ linked: true, passwordAllowed: false })
    mocks.userStatus.mockResolvedValue({ linked: false, passwordAllowed: false })
    await wrapper.get('[data-testid="unlink-company"]').trigger('click')
    await flushPromises()
    expect(mocks.unlink).toHaveBeenCalledWith('u1')
    expect(wrapper.find('[data-testid="unlink-company"]').exists()).toBe(false)
  })
})
