// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import TwoFactorSection from './TwoFactorSection.vue'

const api = vi.hoisted(() => ({
  twoFactorEnabled: vi.fn(),
  startTwoFactorEnrolment: vi.fn(),
  confirmTwoFactorEnrolment: vi.fn(),
  regenerateRecoveryCodes: vi.fn(),
  disableTwoFactor: vi.fn(),
}))
vi.mock('@/features/auth/services/auth.service', () => ({ authService: api }))
vi.mock('qrcode', () => ({ default: { toDataURL: vi.fn().mockResolvedValue('data:image/png;base64,AA') } }))

async function build(enabled: boolean) {
  api.twoFactorEnabled.mockResolvedValue(enabled)
  const w = mount(TwoFactorSection, { global: { plugins: [PrimeVue] } })
  await flushPromises()
  return w
}
const t = (w: ReturnType<typeof mount>, id: string) => w.get(`[data-testid=${id}]`)

describe('two-factor section', () => {
  afterEach(() => vi.clearAllMocks())

  it('says off and starts setup with a QR code and the key', async () => {
    api.startTwoFactorEnrolment.mockResolvedValue({ secret: 'JBSWY3DPEHPK3PXP', otpAuthUri: 'otpauth://totp/x' })
    const w = await build(false)
    expect(t(w, 'two-factor-state').text()).toBe('Two-factor: off')
    await t(w, 'two-factor-start').trigger('click')
    await flushPromises()
    expect(w.find('img').exists()).toBe(true)
    expect(t(w, 'two-factor-secret').text()).toBe('JBSWY3DPEHPK3PXP')
  })

  it('keeps a wrong first code in the setup step', async () => {
    api.startTwoFactorEnrolment.mockResolvedValue({ secret: 'S', otpAuthUri: 'u' })
    api.confirmTwoFactorEnrolment.mockRejectedValue({ response: { status: 400 } })
    const w = await build(false)
    await t(w, 'two-factor-start').trigger('click')
    await flushPromises()
    await t(w, 'two-factor-code').setValue('000000')
    await t(w, 'two-factor-confirm').trigger('click')
    await flushPromises()
    expect(t(w, 'two-factor-error').text()).toContain('Code not accepted.')
    expect(w.find('[data-testid=two-factor-setup]').exists()).toBe(true)
  })

  it('shows ten recovery codes once and needs "I saved them" before Done', async () => {
    const codes = Array.from({ length: 10 }, (_, i) => `code-${i}`)
    api.startTwoFactorEnrolment.mockResolvedValue({ secret: 'S', otpAuthUri: 'u' })
    api.confirmTwoFactorEnrolment.mockResolvedValue(codes)
    const w = await build(false)
    await t(w, 'two-factor-start').trigger('click')
    await flushPromises()
    await t(w, 'two-factor-code').setValue('123456')
    await t(w, 'two-factor-confirm').trigger('click')
    await flushPromises()
    expect(w.findAll('[data-testid=two-factor-codes] li')).toHaveLength(10)
    expect(t(w, 'two-factor-done').attributes('disabled')).toBeDefined()
    await w.get('#two-factor-saved').setValue(true)
    expect(t(w, 'two-factor-done').attributes('disabled')).toBeUndefined()
    await t(w, 'two-factor-done').trigger('click')
    expect(t(w, 'two-factor-state').text()).toBe('Two-factor: on')
    expect(w.text()).not.toContain('code-0')
  })

  it('asks for a current code to turn it off, and says when the wait applies', async () => {
    api.disableTwoFactor.mockRejectedValueOnce({ response: { status: 429 } }).mockResolvedValueOnce(undefined)
    const w = await build(true)
    expect(t(w, 'two-factor-state').text()).toBe('Two-factor: on')
    await t(w, 'two-factor-disable').trigger('click')
    await t(w, 'two-factor-code').setValue('123456')
    await t(w, 'two-factor-step-up-submit').trigger('click')
    await flushPromises()
    expect(t(w, 'two-factor-error').text()).toContain('Wait a moment')
    await t(w, 'two-factor-step-up-submit').trigger('click')
    await flushPromises()
    expect(api.disableTwoFactor).toHaveBeenLastCalledWith('123456')
    expect(t(w, 'two-factor-state').text()).toBe('Two-factor: off')
  })
})
