// @vitest-environment jsdom
import { readFileSync } from 'node:fs'
import { parseEnv } from 'node:util'
import { afterEach, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import { createMemoryHistory, createRouter } from 'vue-router'
import ForgotPasswordView from './ForgotPasswordView.vue'

const forgotPassword = vi.hoisted(() => vi.fn())
vi.mock('../services/auth.service', () => ({ authService: { forgotPassword } }))

afterEach(() => {
  vi.unstubAllEnvs()
  vi.clearAllMocks()
})

it('sends the reset request in a production build without an outside check', async () => {
  const production = parseEnv(readFileSync('.env.production', 'utf8'))
  for (const name of ['VITE_TURNSTILE_ENABLED', 'VITE_TURNSTILE_SITE_KEY']) vi.stubEnv(name, production[name] ?? '')
  forgotPassword.mockResolvedValue(undefined)
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: ForgotPasswordView }] })
  await router.push('/forgot-password')
  const wrapper = mount(ForgotPasswordView, { global: { plugins: [router, PrimeVue] } })

  await wrapper.find('input').setValue('a@b.com')
  await wrapper.find('form').trigger('submit')
  await flushPromises()

  expect(document.querySelector('script[src*="challenges.cloudflare.com"]')).toBeNull()
  expect(forgotPassword).toHaveBeenCalledWith({ email: 'a@b.com', turnstileToken: undefined })
  expect(wrapper.text()).toContain('Check your email')
})
