// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import PrimeVue from 'primevue/config'
import ToastService from 'primevue/toastservice'
import ConfirmationService from 'primevue/confirmationservice'
import AppEditorView from './AppEditorView.vue'
import { appsService } from '../services/apps.service'
import type { AppDeploymentTarget } from '../types/apps.types'
import AppOverview from '../components/AppOverview.vue'
import AppActivity from '../components/AppActivity.vue'
import { appConnectionsService, type AppConnections } from '../services/app-connections.service'
import { connectionWarning } from '../utils/connection-warning'

const asked = vi.hoisted(() => ({ message: '' }))
vi.mock('primevue/useconfirm', () => ({
  useConfirm: () => ({ require: (options: { message?: string; accept?: () => void }) => { asked.message = options.message ?? ''; options.accept?.() } }),
}))

const routeQuery = vi.hoisted((): Record<string, string> => ({}))
vi.mock('vue-router', () => ({
  useRoute: () => ({ params: { id: 'app-1' }, query: routeQuery }),
  useRouter: () => ({ replace: vi.fn().mockResolvedValue(undefined), push: vi.fn().mockResolvedValue(undefined) }),
}))

vi.mock('../services/apps.service', () => ({
  appsService: {
    get: vi.fn().mockResolvedValue({
      id: 'app-1',
      name: 'Agent Keeper',
      summary: 'Turns a machine into an agent runner.',
      canUpdate: true,
      isPublished: false,
      requiresAuthentication: true,
      installedFromRepo: 'rzvdaniel/automaton-apps',
      installedFromFolder: 'maintenance/agent-keeper',
      installedFromCommit: 'b166c9f',
      developmentMode: 'local',
      runtimeSource: 'cli-deploy',
      application: {
        runtime: { command: { executable: 'node', arguments: [], workingDirectory: '.', environment: {}, useShell: false }, port: 8080 },
        build: { command: null, timeoutSeconds: 900 },
        health: { startupTimeoutSeconds: 60 },
        storage: { dataDirectory: 'data', mounts: [] },
        pages: [{ path: '/', label: 'Agent queue' }],
      },
    }),
    listDeploymentTargets: vi.fn().mockResolvedValue([
      {
        id: 't1',
        appId: 'app-1',
        name: 'Live',
        slug: 'live',
        isDefault: true,
        status: 'Running',
        genericRuntimeDeployed: true,
        lastSuccessfulDeploymentAt: new Date().toISOString(),
        cleanupPending: false,
        routePath: '/',
        runner: { id: 'r1', name: 'Automaton-Runner-01', purpose: 'Managed', isHostedRunner: false, isOnline: true },
      },
    ]),
    listActionExecutions: vi.fn().mockResolvedValue([]),
    getSharing: vi.fn().mockResolvedValue({ audience: 'me', people: [] }),
    listSecrets: vi.fn().mockResolvedValue([]),
    getDisk: vi.fn().mockResolvedValue(null),
    getCatalogUpdate: vi.fn().mockResolvedValue({ available: false }),
    getCatalog: vi.fn().mockResolvedValue({ apps: [] }),
  },
}))

vi.mock('../services/app-connections.service', () => ({
  appConnectionsService: { get: vi.fn().mockResolvedValue({ canUse: [], usedBy: [] }) },
}))

vi.mock('../services/action-schedules.service', () => ({
  actionSchedulesService: {
    listActions: vi.fn().mockResolvedValue([]),
    listSchedules: vi.fn().mockResolvedValue([]),
  },
}))

vi.mock('@/features/home/services/home.service', () => ({
  homeService: { get: vi.fn().mockResolvedValue({ needsYou: [], pinned: [] }), pin: vi.fn(), unpin: vi.fn() },
}))

vi.mock('@/features/home/services/notifications.service', () => ({
  notificationsService: { list: vi.fn().mockResolvedValue([]) },
}))

vi.mock('@/features/auth/stores/auth.store', () => ({
  useAuthStore: () => ({ user: { roles: ['User'] } }),
}))

describe('AppEditorView header', () => {
  it('shows green healthy status pill, body-font access pill, and uniform secondary buttons beside primary Open app', async () => {
    setActivePinia(createPinia())
    const wrapper = mount(AppEditorView, {
      global: { plugins: [PrimeVue, ToastService, ConfirmationService], stubs: { RouterLink: true } },
    })
    await flushPromises()

    const health = wrapper.get('[data-testid="app-health"]')
    expect(health.text()).toBe('healthy')
    expect(health.classes()).toContain('health--healthy')

    const access = wrapper.get('[data-testid="app-access"]')
    expect(access.text()).toBe('Only you')
    expect(access.classes()).toContain('pill--access')
    expect(access.classes()).not.toContain('pill')

    for (const testId of ['pin-to-home', 'share-app', 'more-actions']) {
      const btn = wrapper.get(`[data-testid="${testId}"]`)
      expect(btn.classes()).toContain('p-button-outlined')
      expect(btn.classes()).toContain('p-button-secondary')
      expect(btn.classes()).not.toContain('p-button-sm')
    }

    const openBtn = wrapper.get('[data-testid="open-app"]')
    expect(openBtn.classes()).toContain('open-app')
    expect(openBtn.classes()).not.toContain('p-button-outlined')
    expect(appsService.get).toHaveBeenCalledWith('app-1')
  })
})

describe('AppEditorView Open app for an administrator (#2186)', () => {
  it('offers no Open app on another person\'s private app', async () => {
    const original = await appsService.get('app-1')
    vi.mocked(appsService.get).mockResolvedValueOnce({ ...original, canOpen: false })
    setActivePinia(createPinia())
    const wrapper = mount(AppEditorView, { global: { plugins: [PrimeVue, ToastService, ConfirmationService], stubs: { RouterLink: true } } })
    await flushPromises()
    expect(wrapper.find('[data-testid="open-app"]').exists()).toBe(false)
  })
})

describe('AppEditorView pill during an update or deploy (#1929)', () => {
  const mountView = async () => {
    setActivePinia(createPinia())
    const wrapper = mount(AppEditorView, { global: { plugins: [PrimeVue, ToastService, ConfirmationService], stubs: { RouterLink: true } } })
    await flushPromises()
    return wrapper
  }

  it('shows updating… from the click and clears once the app is healthy', async () => {
    const wrapper = await mountView()
    const overview = wrapper.getComponent(AppOverview)
    overview.vm.$emit('work-started', 'updating…')
    await flushPromises()
    expect(wrapper.get('[data-testid="app-health"]').text()).toBe('updating…')
    overview.vm.$emit('work-ended', true)
    await flushPromises()
    expect(wrapper.get('[data-testid="app-health"]').text()).toBe('healthy')
  })

  it('shows a check for updates in the same place, and other work wins over it (#2856)', async () => {
    const wrapper = await mountView()
    const overview = wrapper.getComponent(AppOverview)
    const pill = () => wrapper.get('[data-testid="app-health"]').text()
    overview.vm.$emit('checking-updates', true)
    await flushPromises()
    expect(pill()).toBe('checking for updates…')
    overview.vm.$emit('work-started', 'updating…')
    await flushPromises()
    expect(pill()).toBe('updating…')
    overview.vm.$emit('work-ended', false)
    overview.vm.$emit('checking-updates', false)
    await flushPromises()
    expect(pill()).toBe('healthy')
  })

  it('a failed update clears the pill', async () => {
    const wrapper = await mountView()
    const overview = wrapper.getComponent(AppOverview)
    overview.vm.$emit('work-started', 'deploying…')
    await flushPromises()
    expect(wrapper.get('[data-testid="app-health"]').text()).toBe('deploying…')
    overview.vm.$emit('work-ended', false)
    await flushPromises()
    expect(wrapper.get('[data-testid="app-health"]').text()).toBe('healthy')
  })
})

describe('AppEditorView shows deploying and deleting as they happen (#2400)', () => {
  const mountView = async () => {
    setActivePinia(createPinia())
    const wrapper = mount(AppEditorView, { global: { plugins: [PrimeVue, ToastService, ConfirmationService], stubs: { RouterLink: true } } })
    await flushPromises()
    return wrapper
  }
  const targets = async (patch: Partial<AppDeploymentTarget>): Promise<AppDeploymentTarget[]> => [{ ...(await appsService.listDeploymentTargets('app-1'))[0]!, ...patch }]

  it('shows deploying… and Open app appears after a later poll without remounting', async () => {
    vi.useFakeTimers()
    try {
      vi.mocked(appsService.listDeploymentTargets)
        .mockResolvedValueOnce(await targets({ status: 'Deploying', genericRuntimeDeployed: false }))
      const wrapper = await mountView()
      expect(wrapper.get('[data-testid="app-health"]').text()).toBe('deploying…')
      expect(wrapper.find('[data-testid="open-app"]').exists()).toBe(false)
      await vi.advanceTimersByTimeAsync(3100)
      await flushPromises()
      expect(wrapper.get('[data-testid="app-health"]').text()).toBe('healthy')
      expect(wrapper.find('[data-testid="open-app"]').exists()).toBe(true)
      wrapper.unmount()
    } finally {
      vi.useRealTimers()
    }
  })

  it('confirming Delete shows deleting… and disables the actions; a failed delete restores them', async () => {
    let rejectDelete: (error: Error) => void = () => undefined
    ;(appsService as unknown as { delete: unknown }).delete = vi.fn(() => new Promise((_, reject) => { rejectDelete = reject }))
    const wrapper = await mountView()
    vi.mocked(appConnectionsService.get).mockResolvedValueOnce({ canUse: [], usedBy: [{ app: { id: 'a', name: 'Log Stats' }, allowed: ['GET /x'] }] } as unknown as AppConnections)
    await wrapper.get('[data-testid="more-actions"]').trigger('click')
    ;(document.body.querySelector('[data-testid="more-deleteapp"]') as HTMLElement).click()
    await flushPromises()
    await flushPromises()
    expect(asked.message).toContain('Log Stats uses this app and may stop working.')
    expect(wrapper.get('[data-testid="app-health"]').text()).toBe('deleting…')
    expect(wrapper.get('[data-testid="more-actions"]').attributes('disabled')).toBeDefined()
    expect(wrapper.get('[data-testid="open-app"]').attributes('disabled')).toBeDefined()
    rejectDelete(new Error('nope'))
    await flushPromises()
    expect(wrapper.get('[data-testid="app-health"]').text()).toBe('healthy')
    expect(wrapper.get('[data-testid="more-actions"]').attributes('disabled')).toBeUndefined()
    wrapper.unmount()
  })
})

describe('Deleting an app that others use (#2441)', () => {
  it('names the apps with an approved connection before asking', async () => {
    const item = (id: string, name: string, allowed: string[]) => ({ app: { id, name }, allowed, waiting: [], status: 'approved' })
    const used = { canUse: [], usedBy: [item('a', 'Log Stats', ['GET /x']), item('a', 'Log Stats', ['GET /y']), item('b', 'Server Keeper', ['GET /x']), item('c', 'Only asked', [])] }
    vi.mocked(appConnectionsService.get).mockResolvedValue(used as unknown as AppConnections)
    expect(await connectionWarning('app-1')).toBe(' Log Stats and Server Keeper use this app and may stop working.')
    vi.mocked(appConnectionsService.get).mockRejectedValue(new Error('offline'))
    expect(await connectionWarning('app-1')).toBe(' Studio could not check whether other apps use it.')
    vi.mocked(appConnectionsService.get).mockResolvedValue({ canUse: [], usedBy: [] })
    expect(await connectionWarning('app-1')).toBe('')
  })
})

describe('AppEditorView live output (#2591)', () => {
  const mountActivity = async () => {
    setActivePinia(createPinia())
    const wrapper = mount(AppEditorView, { global: { plugins: [PrimeVue, ToastService, ConfirmationService], stubs: { RouterLink: true, AppActivity: true } } })
    await flushPromises()
    return wrapper.getComponent(AppActivity)
  }

  beforeEach(() => { routeQuery.view = 'activity' })
  afterEach(() => {
    delete routeQuery.view
    vi.unstubAllGlobals()
  })

  it('offers it on a running app without opening a live connection', async () => {
    const connect = vi.fn()
    for (const name of ['WebSocket', 'EventSource', 'fetch']) vi.stubGlobal(name, connect)
    expect((await mountActivity()).props('liveOutputAvailable')).toBe(true)
    expect(connect).not.toHaveBeenCalled()
  })

  it('hides it from someone who does not manage the app', async () => {
    const original = await appsService.get('app-1')
    vi.mocked(appsService.get).mockResolvedValueOnce({ ...original, canUpdate: false })
    expect((await mountActivity()).props('liveOutputAvailable')).toBe(false)
  })
})
