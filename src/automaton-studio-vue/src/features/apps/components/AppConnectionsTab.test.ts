// @vitest-environment jsdom
import { flushPromises, mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import AppConnectionsTab from './AppConnectionsTab.vue'
import type { AppConnection } from '../services/app-connections.service'

vi.mock('primevue/usetoast', () => ({ useToast: () => ({ add: vi.fn() }) }))
vi.mock('primevue/useconfirm', () => ({ useConfirm: () => ({ require: (options: { accept?: () => void }) => options.accept?.() }) }))
const service = vi.hoisted(() => ({ choose: vi.fn(), decide: vi.fn(), remove: vi.fn(), renewToken: vi.fn() }))
vi.mock('../services/app-connections.service', () => ({ appConnectionsService: service }))

const party = (id: string, name: string, available = true) => ({ id, name, owner: 'Ana', audience: 'me' as const, available })
const connection = (over: Partial<AppConnection> = {}): AppConnection => ({
  name: 'LOGS', status: 'waiting', app: party('stats', 'Log Stats'), provider: party('logs', 'VictoriaLogs'), wantedApp: 'victorialogs', offer: 'search',
  summary: 'Search and read all logs', cannot: 'Write or delete logs', allowed: [], waiting: ['GET /search/*'], declined: [], approvalAllows: ['GET /search/*'],
  needsAdministrator: false, alsoUses: [], choices: [], fingerprint: 'F1', canApprove: true, canReject: true, ...over,
})
const approved = (over: Partial<AppConnection> = {}) => connection({ status: 'approved', allowed: ['GET /search/*'], waiting: [], ...over })

function mountTab(appId: string, canUse: AppConnection[], usedBy: AppConnection[]) {
  return mount(AppConnectionsTab, {
    props: { appId, state: { canUse, usedBy }, failed: false },
    global: { plugins: [PrimeVue], stubs: { Select: { name: 'Select', props: ['modelValue', 'options'], template: '<select />' }, Dialog: { props: ['visible', 'header'], template: '<div v-if="visible"><h1>{{ header }}</h1><slot /><slot name="footer" /></div>' } } },
  })
}

describe('AppConnectionsTab', () => {
  beforeEach(() => vi.resetAllMocks())

  it('shows an empty list as one line', () => {
    const wrapper = mountTab('logs', [], [])
    expect(wrapper.get('[data-testid="connections-canUse"]').text()).toBe('This app can useNo other app.')
    expect(wrapper.get('[data-testid="connections-usedBy"]').text()).toBe('Apps that can use this oneNo app.')
  })

  it('says what the other app can and cannot do before approving, and approves what was shown', async () => {
    const request = connection()
    const wrapper = mountTab('logs', [], [request])
    await wrapper.get('[data-testid="request-review"]').trigger('click')
    const review = wrapper.get('[data-testid="connection-review"]').text()
    for (const text of ['Search and read all logs', 'Write or delete logs', 'GET /search/*', 'Ana', 'Only its owner']) expect(review).toContain(text)
    await wrapper.get('[data-testid="connection-approve"]').trigger('click')
    await flushPromises()
    expect(service.decide).toHaveBeenCalledWith(request, true)
    expect(wrapper.emitted('changed')).toHaveLength(1)
    expect(wrapper.find('[data-testid="connection-review"]').exists()).toBe(false)
  })

  it('names who can approve instead of offering it', async () => {
    const wrapper = mountTab('logs', [], [connection({ needsAdministrator: true, canApprove: false })])
    await wrapper.get('[data-testid="request-review"]').trigger('click')
    expect(wrapper.find('[data-testid="connection-approve"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="connection-who"]').text()).toContain('Only a system administrator')
    await wrapper.get('[data-testid="request-reject"]').trigger('click')
    expect(service.decide).toHaveBeenCalledWith(expect.anything(), false)
  })

  it('offers to remove a connection that asks for more, and to approve a rejected one', async () => {
    const more = approved({ waiting: ['GET /live'] })
    const wrapper = mountTab('logs', [], [more])
    expect(wrapper.get('[data-testid="connection-request"]').text()).toContain('now asks for more')
    await wrapper.get('[data-testid="connection-open"]').trigger('click')
    await wrapper.get('[data-testid="review-remove"]').trigger('click')
    expect(service.remove).toHaveBeenCalledWith(more)

    const rejected = connection({ status: 'rejected', waiting: [], declined: ['GET /search/*'] })
    const second = mountTab('logs', [], [rejected])
    await second.get('[data-testid="connection-open"]').trigger('click')
    expect(second.find('[data-testid="connection-renew"]').exists()).toBe(false)
    await second.get('[data-testid="connection-approve"]').trigger('click')
    expect(service.decide).toHaveBeenCalledWith(rejected, true)
  })

  it('lets the asking side renew the token', async () => {
    const wrapper = mountTab('stats', [approved()], [])
    await wrapper.get('[data-testid="connection-open"]').trigger('click')
    await wrapper.get('[data-testid="connection-renew"]').trigger('click')
    expect(service.renewToken).toHaveBeenCalled()
  })

  it('lists waiting ones first, shows five, then all', async () => {
    const many = Array.from({ length: 6 }, (_, i) => approved({ app: party(`a${i}`, `App ${i}`) }))
    const wrapper = mountTab('logs', [], [...many, connection()])
    const rows = () => wrapper.findAll('[data-testid="connection"]')
    expect(rows()).toHaveLength(5)
    expect(rows()[0]!.text()).toContain('Log Stats')
    await wrapper.get('[data-testid="connections-all"]').trigger('click')
    expect(rows()).toHaveLength(7)
  })

  it('shows a stopped provider as unavailable', () => {
    const wrapper = mountTab('stats', [approved({ provider: party('logs', 'VictoriaLogs', false) })], [])
    expect(wrapper.get('[data-testid="connection-unavailable"]').text()).toContain('VictoriaLogs is not running.')
    expect(wrapper.get('[data-testid="connection"]').text()).toContain('Unavailable')
  })

  it('removes a connection, and shows why a change was refused', async () => {
    service.remove.mockRejectedValue({ response: { data: { message: 'The connection changed in the meantime.' } } })
    const wrapper = mountTab('stats', [approved()], [])
    await wrapper.get('[data-testid="connection-remove"]').trigger('click')
    await flushPromises()
    expect(service.remove).toHaveBeenCalled()
    expect(wrapper.get('[data-testid="connections-error"]').text()).toBe('The connection changed in the meantime.')
  })

  it('asks nothing until a person chose the app', async () => {
    const open = connection({ status: 'choose-app', provider: null, waiting: [], choices: [{ id: 'logs', name: 'VictoriaLogs', suggested: true }] })
    const wrapper = mountTab('stats', [open], [])
    expect(wrapper.get('[data-testid="connection-choose"]').attributes('disabled')).toBeDefined()
    wrapper.getComponent({ name: 'Select' }).vm.$emit('update:modelValue', 'logs')
    await flushPromises()
    await wrapper.get('[data-testid="connection-choose"]').trigger('click')
    expect(service.choose).toHaveBeenCalledWith(open, 'logs')
    expect(mountTab('stats', [{ ...open, choices: [] }], []).text()).toContain('Not installed')
  })
})
