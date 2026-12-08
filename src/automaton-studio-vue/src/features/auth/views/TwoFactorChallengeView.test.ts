// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { ref } from 'vue'
import PrimeVue from 'primevue/config'
import { createMemoryHistory, createRouter } from 'vue-router'
import TwoFactorChallengeView from './TwoFactorChallengeView.vue'

const state = vi.hoisted(() => ({ verify: vi.fn(), cancel: vi.fn() }))
const challenge = ref<{ token: string; methods: string[] } | null>({ token: 't', methods: ['totp', 'recoverycode'] })
const error = ref<string | null>(null)
const waitMessage = ref<string | null>(null)
vi.mock('../composables/useAuth', () => ({
  useAuth: () => ({
    challenge, error, waitMessage, isLoading: ref(false),
    verifyTwoFactor: state.verify, cancelChallenge: state.cancel,
  }),
}))

async function mountView() {
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: TwoFactorChallengeView }] })
  await router.push('/two-factor?redirect=/apps')
  await router.isReady()
  const wrapper = mount(TwoFactorChallengeView, { attachTo: document.body, global: { plugins: [router, PrimeVue] } })
  await flushPromises()
  return wrapper
}

describe('two-factor challenge screen', () => {
  afterEach(() => {
    vi.clearAllMocks()
    error.value = null
    waitMessage.value = null
    document.body.innerHTML = ''
  })

  it('asks for the code and sends it as an authenticator code', async () => {
    state.verify.mockResolvedValue(true)
    const w = await mountView()
    expect(w.text()).toContain('Enter your code')
    await w.get('[data-test=two-factor-input]').setValue('12345')
    await w.get('form').trigger('submit')
    expect(state.verify).toHaveBeenCalledWith('totp', '12345', '/apps')
  })

  it('switches the field to a recovery code', async () => {
    state.verify.mockResolvedValue(true)
    const w = await mountView()
    await w.get('[data-test=two-factor-toggle]').trigger('click')
    expect(w.text()).toContain('Use a recovery code')
    expect(w.text()).toContain('Recovery code')
    await w.get('[data-test=two-factor-input]').setValue('abcd-efgh')
    await w.get('form').trigger('submit')
    expect(state.verify).toHaveBeenCalledWith('recoverycode', 'abcd-efgh', '/apps')
  })

  it('shows a wrong code and keeps it selected', async () => {
    state.verify.mockResolvedValue(false)
    error.value = 'Code not accepted.'
    const w = await mountView()
    await w.get('[data-test=two-factor-input]').setValue('000000')
    await flushPromises()
    expect(w.get('[data-test=two-factor-error]').text()).toContain('Code not accepted.')
    expect((w.get('[data-test=two-factor-input]').element as HTMLInputElement).value).toBe('000000')
  })

  it('focuses the code box on arrival and after switching kind', async () => {
    const w = await mountView()
    const input = w.get('[data-test=two-factor-input]').element
    expect(document.activeElement).toBe(input)
    ;(input as HTMLInputElement).blur()
    await w.get('[data-test=two-factor-toggle]').trigger('click')
    await flushPromises()
    expect(document.activeElement).toBe(input)
  })

  it('submits six digits once, ignoring spaces, and not five', async () => {
    state.verify.mockResolvedValue(false)
    const w = await mountView()
    const input = w.get('[data-test=two-factor-input]')
    await input.setValue('12345')
    await flushPromises()
    expect(state.verify).not.toHaveBeenCalled()
    await input.setValue('123 456')
    await flushPromises()
    expect(state.verify).toHaveBeenCalledTimes(1)
    expect(state.verify).toHaveBeenCalledWith('totp', '123456', '/apps')
    await w.get('[data-test=two-factor-input]').setValue('123456 ')
    await flushPromises()
    expect(state.verify).toHaveBeenCalledTimes(1)
  })

  it('never auto-submits recovery codes', async () => {
    const w = await mountView()
    await w.get('[data-test=two-factor-toggle]').trigger('click')
    await w.get('[data-test=two-factor-input]').setValue('123456')
    await flushPromises()
    expect(state.verify).not.toHaveBeenCalled()
  })

  it('tells the user to wait and that a recovery code still works', async () => {
    waitMessage.value = 'Too many wrong codes. Wait a moment and try again. A recovery code still works.'
    const w = await mountView()
    const text = w.get('[data-test=two-factor-wait]').text()
    expect(text).toContain('Wait a moment')
    expect(text).toContain('recovery code still works')
  })
})
