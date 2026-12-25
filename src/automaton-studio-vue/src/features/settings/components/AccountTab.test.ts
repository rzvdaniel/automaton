// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import AccountTab from './AccountTab.vue'

const { changePassword, logout, replace } = vi.hoisted(() => ({ changePassword: vi.fn(), logout: vi.fn(), replace: vi.fn() }))
vi.mock('@/features/auth/services/auth.service', () => ({ authService: { changePassword } }))
vi.mock('@/features/auth/stores/auth.store', () => ({ useAuthStore: () => ({ user: { name: 'A', email: 'a@example.com' }, logout }) }))
vi.mock('vue-router', () => ({ useRouter: () => ({ replace }) }))
vi.mock('primevue/usetoast', () => ({ useToast: () => ({ add: vi.fn() }) }))

afterEach(() => {
  vi.clearAllMocks()
  document.body.innerHTML = ''
})

async function submit() {
  const wrapper = mount(AccountTab, { attachTo: document.body, global: { plugins: [PrimeVue], stubs: { TwoFactorSection: true, CompanyAccountSection: true } } })
  await flushPromises()
  await wrapper.findAll('button').find(button => button.text() === 'Change password')!.trigger('click')
  await flushPromises()
  for (const [id, value] of [['oldPassword', 'Old-password-1'], ['newPassword', 'New-password-1'], ['confirmNewPassword', 'New-password-1']] as const) {
    const input = document.querySelector<HTMLInputElement>(`#${id} input, input#${id}`)!
    input.value = value
    input.dispatchEvent(new Event('input'))
  }
  await flushPromises()
  document.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }))
  await flushPromises()
}

it('signs out and asks for the new password after a change', async () => {
  changePassword.mockResolvedValue(undefined)
  await submit()
  expect(changePassword).toHaveBeenCalledWith({ oldPassword: 'Old-password-1', newPassword: 'New-password-1' })
  expect(logout).toHaveBeenCalledOnce()
  expect(replace).toHaveBeenCalledWith({ path: '/login', query: { passwordChanged: 'true' } })
})

it('stays signed in when the password is refused', async () => {
  changePassword.mockRejectedValue({ response: { data: { message: 'Incorrect password.' } } })
  await submit()
  expect(changePassword).toHaveBeenCalledOnce()
  expect(logout).not.toHaveBeenCalled()
  expect(document.body.textContent).toContain('Incorrect password.')
})
