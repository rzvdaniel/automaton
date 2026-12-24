// @vitest-environment jsdom
import { flushPromises, mount } from '@vue/test-utils'
import { expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter, RouterView } from 'vue-router'
import AcceptInvitationView from './AcceptInvitationView.vue'

const acceptInvitation = vi.hoisted(() => vi.fn().mockResolvedValue(undefined))
vi.mock('../services/organizationsService', () => ({ organizationsService: { acceptInvitation } }))
vi.mock('primevue/usetoast', () => ({ useToast: () => ({ add: vi.fn() }) }))

it.each(['#', '?'])('accepts the invitation of a link with the token after %s', async (separator) => {
  acceptInvitation.mockClear()
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:all(.*)*', component: AcceptInvitationView }] })
  await router.push(`/organizations/invitations/accept${separator}token=abc-123`)
  mount(RouterView, { global: { plugins: [router], stubs: { AuthCard: true } } })
  await flushPromises()
  expect(acceptInvitation).toHaveBeenCalledWith('abc-123')

  await router.push(`/organizations/invitations/accept${separator}token=second`)
  await flushPromises()
  expect(acceptInvitation).toHaveBeenLastCalledWith('second')
})
