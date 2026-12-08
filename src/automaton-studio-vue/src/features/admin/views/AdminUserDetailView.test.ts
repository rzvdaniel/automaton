// @vitest-environment jsdom
import { flushPromises, mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import ConfirmationService from 'primevue/confirmationservice'
import ToastService from 'primevue/toastservice'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import AdminUserDetailView from './AdminUserDetailView.vue'

const mocks = vi.hoisted(() => ({
  getUser: vi.fn(),
  resetTwoFactor: vi.fn(),
  userId: { value: 'admin-1' },
}))
vi.mock('vue-router', () => ({
  useRoute: () => ({ params: { userId: 'u1' } }),
  useRouter: () => ({ push: vi.fn() }),
}))
vi.mock('../services/adminUsersService', () => ({
  adminUsersService: { getUser: mocks.getUser, resetTwoFactor: mocks.resetTwoFactor },
}))
vi.mock('@/features/auth/stores/auth.store', () => ({
  useAuthStore: () => ({ userId: mocks.userId.value, user: { roles: ['SysAdmin'] } }),
}))

const person = {
  id: 'u1', name: 'Dana', email: 'dana@example.com', roles: [], isLocked: false, emailConfirmed: true,
  appCount: 0, publishedAppCount: 0, privateAppCount: 0,
}
const DialogStub = {
  props: ['visible'],
  template: '<div v-if="visible" data-testid="dialog"><slot /><slot name="footer" /></div>',
}

async function open() {
  mocks.getUser.mockResolvedValue(person)
  const wrapper = mount(AdminUserDetailView, {
    global: {
      plugins: [PrimeVue, ToastService, ConfirmationService],
      stubs: { Dialog: DialogStub, PageHead: true },
    },
  })
  await flushPromises()
  return wrapper
}

describe('AdminUserDetailView two-factor reset', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    mocks.userId.value = 'admin-1'
  })

  it('asks for the administrator code before resetting', async () => {
    mocks.resetTwoFactor.mockResolvedValue(undefined)
    const wrapper = await open()
    expect(wrapper.find('[data-testid="dialog"]').exists()).toBe(false)

    await wrapper.find('[data-testid="reset-two-factor"]').trigger('click')
    expect(wrapper.find('[data-testid="dialog"]').text()).toContain('Reset two-factor sign-in for Dana')
    expect(wrapper.find('[data-testid="confirm-reset"]').attributes('disabled')).toBeDefined()

    await wrapper.find('[data-testid="own-code"]').setValue('123456')
    await wrapper.find('[data-testid="confirm-reset"]').trigger('click')
    await flushPromises()

    expect(mocks.resetTwoFactor).toHaveBeenCalledWith('u1', '123456')
    expect(wrapper.find('[data-testid="dialog"]').exists()).toBe(false)
  })

  it('keeps the dialog open when the code is refused', async () => {
    mocks.resetTwoFactor.mockRejectedValue({ response: { data: { message: 'Code not accepted.' } } })
    const wrapper = await open()
    await wrapper.find('[data-testid="reset-two-factor"]').trigger('click')
    await wrapper.find('[data-testid="own-code"]').setValue('000000')
    await wrapper.find('[data-testid="confirm-reset"]').trigger('click')
    await flushPromises()

    expect(wrapper.find('[data-testid="dialog"]').exists()).toBe(true)
  })

  it('offers no reset on your own account', async () => {
    mocks.userId.value = 'u1'
    const wrapper = await open()
    expect(wrapper.find('[data-testid="reset-two-factor"]').exists()).toBe(false)
  })
})
