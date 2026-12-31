// @vitest-environment jsdom
import { describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import ToastService from 'primevue/toastservice'
import AppOverview from './AppOverview.vue'
import type { App } from '../types/apps.types'

const spies = vi.hoisted(() => new Map<string | symbol, ReturnType<typeof vi.fn>>())
vi.mock('../services/apps.service', () => ({
  appsService: new Proxy({}, {
    get: (_, key) => {
      if (!spies.has(key)) spies.set(key, vi.fn().mockResolvedValue([]))
      return spies.get(key)
    },
  }),
}))
import { appsService } from '../services/apps.service'

const mountOverview = (extra: Partial<App>, more: Record<string, unknown> = {}) => mount(AppOverview, {
  props: {
    app: { id: 'app-1', name: 'Backup', isPaused: false, canUpdate: true, ...extra } as App,
    targets: [], executions: [], schedules: [], actions: [], address: '', sharing: null,
    ...more,
  },
  global: { plugins: [PrimeVue, ToastService], stubs: { RouterLink: true } },
})

describe('AppOverview layout', () => {
  it('shows Live full width when there are no schedules and omits What it does', async () => {
    const wrapper = mountOverview({
      installedFromRepo: 'rzvdaniel/automaton-apps',
      installedFromFolder: 'maintenance/agent-keeper',
      installedFromCommit: 'b166c9f1234',
    }, {
      address: 'https://app-9f7bcfc71234567890abcdef12345678.apps.runner-01.automaton.monster/',
      targets: [{ id: 't1', isDefault: true, status: 'Running', lastSuccessfulDeploymentAt: new Date(Date.now() - 3600_000).toISOString(), runner: { id: 'r1', name: 'Automaton-Runner-01', isOnline: true } }],
    })
    await flushPromises()
    expect(wrapper.find('[data-testid="restart-app"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="pause-card"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="addresses"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="permissions-card"]').exists()).toBe(false)
    expect(wrapper.text()).not.toContain('What it does')
    expect(wrapper.find('[data-testid="saved-versions"]').exists()).toBe(false)
    expect(wrapper.text()).not.toContain('Saved versions')
    expect(wrapper.find('[data-testid="scheduled-card"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="live-card"]').classes()).toContain('card--wide')
    expect(wrapper.get('[data-testid="live-address"]').text()).toBe('app-9f7bcfc7….apps.runner-01.automaton.monster')
    expect(wrapper.get('[data-testid="live-who"]').text()).toBe('Only you can open it')
    expect(wrapper.get('[data-testid="installed-from"]').text()).toContain('rzvdaniel/automaton-apps/maintenance/agent-keeper')
    expect(wrapper.get('[data-testid="runs-on"]').find('[data-testid="installed-from"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="running-commit"]').text()).toBe('b166c9f')
    expect(wrapper.get('[data-testid="runs-on"]').text()).toContain('View source')
  })

  it('shows Scheduled card beside Live and updates last run when Run now starts an Action', async () => {
    vi.mocked(appsService.runAction).mockResolvedValue({
      id: 'run-2',
      appId: 'app-1',
      moduleKey: 'pick-up',
      status: 'Succeeded',
      createdAtUtc: new Date().toISOString(),
    } as never)
    const wrapper = mountOverview({}, {
      schedules: [{
        id: 's1',
        applicationId: 'app-1',
        actionKey: 'pick-up',
        name: 'Pick up',
        executionScope: 'AppRunner',
        scheduleType: 'Cron',
        cronExpression: '*/10 * * * *',
        timeZone: 'UTC',
        enabled: true,
        nextRunAtUtc: new Date(Date.now() + 600_000).toISOString(),
        concurrencyPolicy: 'SkipIfRunning',
        misfirePolicy: 'Skip',
      }],
      executions: [{
        id: 'run-1',
        appId: 'app-1',
        moduleKey: 'pick-up',
        status: 'Failed',
        failureSummary: 'token expired',
        createdAtUtc: new Date(Date.now() - 3600_000).toISOString(),
      }],
    })
    await flushPromises()
    expect(wrapper.get('[data-testid="live-card"]').classes()).not.toContain('card--wide')
    const sched = wrapper.get('[data-testid="scheduled-card"]')
    expect(sched.text()).toContain('Pick up')
    expect(sched.text()).toContain('every 10 minutes')
    expect(sched.get('[data-testid="scheduled-last-run"]').text()).toContain('Last run failed: token expired')
    expect(sched.get('[data-testid="scheduled-last-run"]').classes()).toContain('sched-run--bad')

    await sched.get('[data-testid="schedule-run-now"]').trigger('click')
    await flushPromises()
    expect(appsService.runAction).toHaveBeenCalledWith('app-1', 'pick-up', {})
    expect(sched.get('[data-testid="scheduled-last-run"]').text()).toContain('ok')
    expect(sched.get('[data-testid="scheduled-last-run"]').classes()).toContain('sched-run--ok')
    expect(wrapper.emitted('executions-changed')).toBeTruthy()
  })

  it('shows the Disk card without default data folder data, and shows non-default data folders', async () => {
    vi.mocked(appsService.getDisk).mockResolvedValue({ appId: 'app-1', totalBytes: 244 * 1024 ** 2, imageBytes: 143 * 1024 ** 2, filesBytes: 101 * 1024 ** 2, hostDiskTotalBytes: 39 * 1024 ** 3, hostDiskAvailableBytes: 32 * 1024 ** 3 } as never)
    const defaultFolder = mountOverview({ application: { storage: { dataDirectory: 'data', mounts: [] } } as never })
    await flushPromises()
    expect(defaultFolder.get('[data-testid="disk-total"]').text()).toBe('244 MB')
    expect(defaultFolder.get('[data-testid="host-disk"]').text()).toContain('warning at 80%')
    expect(defaultFolder.find('[data-testid="disk-data-folder"]').exists()).toBe(false)

    const customFolder = mountOverview({ application: { runtime: { command: { executable: 'node' } }, storage: { dataDirectory: 'var/db', mounts: [] } } as never })
    await flushPromises()
    expect(customFolder.get('[data-testid="disk-data-folder"]').text()).toBe('data folder var/db')
  })
})

describe('AppOverview catalog update', () => {
  it('asks for an update even when no install source is recorded yet (#1080)', async () => {
    const getUpdate = vi.mocked(appsService.getCatalogUpdate)
    getUpdate.mockClear()
    getUpdate.mockResolvedValue({ available: false } as never)
    mountOverview({ installedFromRepo: null } as Partial<App>)
    await flushPromises()
    expect(getUpdate).toHaveBeenCalledWith('app-1', false)
  })

  it('does not ask when the viewer cannot update the app', async () => {
    const getUpdate = vi.mocked(appsService.getCatalogUpdate)
    getUpdate.mockClear()
    mountOverview({ canUpdate: false })
    await flushPromises()
    expect(getUpdate).not.toHaveBeenCalled()
  })

  it('shows why the app was paused next to the Paused status, and nothing once it runs again', async () => {
    const paused = mountOverview({ isPaused: true, pausedReason: 'Sends spam' })
    await flushPromises()
    expect(paused.get('[data-testid="paused-reason"]').text()).toContain('Sends spam')
    const running = mountOverview({ isPaused: false, pausedReason: null })
    await flushPromises()
    expect(running.find('[data-testid="paused-reason"]').exists()).toBe(false)
  })

  it('shows the short failure line and keeps the full log behind Show details', async () => {
    const getUpdate = vi.mocked(appsService.getCatalogUpdate)
    getUpdate.mockResolvedValue({ available: true, installedCommit: 'a1', latestCommit: 'a1', edited: false, deployFailed: true, deployError: 'Build failed:\nTraceback (most recent call last):\nValueError: bad pin', newSecrets: [], newSettings: [], newPermissions: [] } as never)
    const wrapper = mountOverview({ installedFromRepo: 'o/apps' } as Partial<App>)
    await flushPromises()
    expect(wrapper.get('[data-testid="update-deploy-error"]').text()).toContain('Build failed: ValueError: bad pin')
    expect(wrapper.text()).not.toContain('Traceback')
    await wrapper.get('[data-testid="update-deploy-details-toggle"]').trigger('click')
    expect(wrapper.get('[data-testid="update-deploy-details"]').text()).toContain('Traceback (most recent call last)')
  })
})

describe("AppOverview catalog update with the owner's edits (#1956)", () => {
  const base = { available: true, installedCommit: 'aaaaaaa1', latestCommit: 'bbbbbbb2', newSecrets: [], newSettings: [], newPermissions: [] }
  const show = async (update: Record<string, unknown>) => {
    vi.mocked(appsService.getCatalogUpdate).mockResolvedValue({ ...base, ...update } as never)
    const wrapper = mountOverview({ installedFromRepo: 'o/apps' } as Partial<App>)
    await flushPromises()
    return wrapper
  }

  it('not edited: a plain Update and no edit warning', async () => {
    const wrapper = await show({ edited: false, editedFiles: [] })
    expect(wrapper.get('[data-testid="update-apply"]').text()).toBe('Update')
    expect(wrapper.find('[data-testid="update-keep"]').exists()).toBe(false)
    expect(wrapper.text()).not.toContain('replaces')
  })

  it('edits equal the new version: says so, no warning, normal Update', async () => {
    const wrapper = await show({ edited: false, editsMatchLatest: true, editedFiles: [] })
    expect(wrapper.get('[data-testid="update-edits-match"]').text()).toContain('already in this version')
    expect(wrapper.get('[data-testid="update-apply"]').text()).toBe('Update')
    expect(wrapper.text()).not.toContain('replaces your changes')
  })

  it('real edit: lists the files with their diff, offers Keep my version and Replace and update', async () => {
    const wrapper = await show({ edited: true, editedFiles: [{ path: 'index.html', status: 'changed', binary: false, diff: '- two\n+ 2' }, { path: 'logo.png', status: 'changed', binary: true, diff: null }] })
    expect(wrapper.get('[data-testid="update-edited"]').text()).toContain('You changed 2 files: index.html, logo.png')
    expect(wrapper.get('[data-testid="update-edit-diffs"]').text()).toContain('+ 2')
    expect(wrapper.get('[data-testid="update-edit-diffs"]').text()).toContain('Binary file changed.')
    expect(wrapper.get('[data-testid="update-apply"]').text()).toBe('Replace and update')
    await wrapper.get('[data-testid="update-keep"]').trigger('click')
    await flushPromises()
    expect(appsService.setCatalogUpdatesPaused).toHaveBeenCalledWith('app-1', true)
    expect(wrapper.get('[data-testid="update-paused"]').text()).toContain('Resume catalog updates')
    expect(wrapper.find('[data-testid="update-card"]').exists()).toBe(false)
  })

  it('shows the stopped state and resumes catalog updates', async () => {
    const wrapper = await show({ available: false, paused: true })
    expect(wrapper.get('[data-testid="update-paused"]').text()).toContain('stopped')
    await wrapper.get('[data-testid="update-paused"] button').trigger('click')
    await flushPromises()
    expect(appsService.setCatalogUpdatesPaused).toHaveBeenCalledWith('app-1', false)
  })
})

describe('AppOverview waiting permissions', () => {
  it('shows a notice with Approve and Deny near the top for an administrator', async () => {
    const wrapper = mountOverview({}, { waitingPermissions: ['notify:email'] })
    await flushPromises()
    const notice = wrapper.get('[data-testid="permission-notice"]')
    expect(notice.text()).toContain('notify:email')
    await notice.get('[aria-label="Approve notify:email"]').trigger('click')
    await notice.get('[aria-label="Deny notify:email"]').trigger('click')
    expect(wrapper.emitted('decide-permission')).toEqual([['notify:email', true], ['notify:email', false]])
  })

  it('shows no notice or buttons when nothing is given (owner without admin rights)', async () => {
    const wrapper = mountOverview({})
    await flushPromises()
    expect(wrapper.find('[data-testid="permission-notice"]').exists()).toBe(false)
  })
})

describe('AppOverview never-deployed app (#1844)', () => {
  const notDeployed = [{ id: 't', isDefault: true, status: 'NotDeployed' }]
  const withSecret = { application: { secrets: [{ name: 'HEAD_COUNTER_TOKEN' }, { name: 'OPT', optional: true }] } } as Partial<App>
  const mountNotDeployed = () => (vi.mocked(appsService.getCatalogUpdate).mockResolvedValue({ available: false } as never), mount(AppOverview, {
    props: { app: { id: 'app-1', name: 'Head', isPaused: false, canUpdate: true, ...withSecret } as App, targets: notDeployed as never, executions: [], schedules: [], actions: [], address: '', sharing: null },
    global: { plugins: [PrimeVue, ToastService], stubs: { RouterLink: true } },
  }))

  it('disables Deploy with the reason while a required secret is missing', async () => {
    vi.mocked(appsService.listSecrets).mockResolvedValue([])
    const wrapper = mountNotDeployed()
    await flushPromises()
    expect(wrapper.get('[data-testid="deploy-blocked"]').text()).toContain('HEAD_COUNTER_TOKEN')
    expect(wrapper.get('[data-testid="deploy-button"]').attributes('disabled')).toBeDefined()
  })

  it('deploys the stored source once the secret is saved', async () => {
    vi.mocked(appsService.listSecrets).mockResolvedValue([{ name: 'HEAD_COUNTER_TOKEN', version: 1, updatedAtUtc: '' }])
    vi.mocked(appsService.deployStoredSource).mockResolvedValue({ operationId: 'op', status: 'Pending' } as never)
    vi.mocked(appsService.getDeploymentOperation).mockResolvedValue({ status: 'Succeeded' } as never)
    const wrapper = mountNotDeployed()
    await flushPromises()
    expect(wrapper.find('[data-testid="deploy-blocked"]').exists()).toBe(false)
    await wrapper.get('[data-testid="deploy-button"]').trigger('click')
    await flushPromises()
    expect(appsService.deployStoredSource).toHaveBeenCalledWith('app-1')
    expect(wrapper.emitted('targets-changed')).toBeTruthy()
  })

  it('asks for the secrets an update adds and saves them before updating', async () => {
    vi.mocked(appsService.getCatalogUpdate).mockResolvedValue({ available: true, installedCommit: 'a', latestCommit: 'b', edited: false, newSecrets: ['AGENT_GH_TOKEN'], newSettings: [], newPermissions: [] } as never)
    vi.mocked(appsService.applyCatalogUpdate).mockResolvedValue({ operationId: 'op', status: 'Pending' } as never)
    const wrapper = mountOverview({})
    await flushPromises()
    await wrapper.get('[data-testid="update-secret-AGENT_GH_TOKEN"]').setValue('v')
    await wrapper.findAll('button').find((b) => b.text() === 'Update')!.trigger('click')
    await flushPromises()
    expect(appsService.setSecret).toHaveBeenCalledWith('app-1', 'AGENT_GH_TOKEN', 'v')
    expect(appsService.applyCatalogUpdate).toHaveBeenCalledWith('app-1', false, 'b')
  })
})

describe('AppOverview announces update work (#1929)', () => {
  const base = { available: true, installedCommit: 'aaaaaaa1', latestCommit: 'bbbbbbb2', edited: false, editedFiles: [], newSecrets: [], newSettings: [], newPermissions: [] }
  const run = async (apply: () => Promise<unknown>) => {
    vi.mocked(appsService.getCatalogUpdate).mockResolvedValue(base as never)
    vi.mocked(appsService.applyCatalogUpdate).mockImplementation(apply as never)
    const wrapper = mountOverview({ installedFromRepo: 'o/apps' } as Partial<App>)
    await flushPromises()
    await wrapper.get('[data-testid="update-apply"]').trigger('click')
    await flushPromises()
    return wrapper
  }
  it('emits started then ended(true) for an update', async () => {
    const wrapper = await run(async () => ({ operationId: 'op', status: 'Pending' }))
    expect(wrapper.emitted('work-started')?.[0]).toEqual(['updating…'])
    expect(wrapper.emitted('work-ended')?.[0]).toEqual([true])
  })
  it('emits ended(false) when the update fails', async () => {
    const wrapper = await run(async () => { throw new Error('boom') })
    expect(wrapper.emitted('work-ended')?.[0]).toEqual([false])
  })
})

describe('AppOverview shows the check for updates (#2856)', () => {
  const answer = (patch: object) => ({ available: false, installedCommit: 'aaaaaaa1', latestCommit: null, edited: false, editedFiles: [], newSecrets: [], newSettings: [], newPermissions: [], ...patch }) as never
  const note = (wrapper: ReturnType<typeof mountOverview>) => wrapper.find('[data-testid="update-check"]')

  it('announces only a check that takes longer than half a second, and its end', async () => {
    vi.useFakeTimers()
    try {
      let finish = (_: never) => {}
      vi.mocked(appsService.getCatalogUpdate).mockReturnValue(new Promise((resolve) => { finish = resolve as never }))
      const wrapper = mountOverview({})
      await vi.advanceTimersByTimeAsync(400)
      expect(wrapper.emitted('checking-updates')?.flat()).not.toContain(true)
      await vi.advanceTimersByTimeAsync(200)
      expect(wrapper.emitted('checking-updates')?.slice(-1)[0]).toEqual([true])
      expect(note(wrapper).exists()).toBe(false)
      finish(answer({ available: true, latestCommit: 'bbbbbbb2', checked: true }))
      await flushPromises()
      expect(wrapper.emitted('checking-updates')?.slice(-1)[0]).toEqual([false])
      expect(wrapper.find('[data-testid="update-card"]').exists()).toBe(true)
      expect(note(wrapper).exists()).toBe(false)

      vi.mocked(appsService.getCatalogUpdate).mockResolvedValue(answer({ checked: true }))
      const quick = mountOverview({})
      await vi.advanceTimersByTimeAsync(2000)
      expect(quick.emitted('checking-updates')?.flat()).not.toContain(true)
    } finally { vi.useRealTimers() }
  })

  it('ends the check when the tab closes', async () => {
    vi.useFakeTimers()
    try {
      vi.mocked(appsService.getCatalogUpdate).mockReturnValue(new Promise(() => {}))
      const wrapper = mountOverview({})
      await vi.advanceTimersByTimeAsync(600)
      const checking = wrapper.emitted('checking-updates')
      wrapper.unmount()
      expect(checking?.slice(-1)[0]).toEqual([false])
    } finally { vi.useRealTimers() }
  })

  it.each([[true, 'Up to date'], [false, 'Could not check for updates']])('after a retried deploy with checked=%s says %s', async (checked, text) => {
    vi.mocked(appsService.getCatalogUpdate).mockResolvedValue(answer({ available: true, deployFailed: true, latestCommit: 'aaaaaaa1', checked }))
    vi.mocked(appsService.applyCatalogUpdate).mockResolvedValue({ operationId: 'op', status: 'Pending' } as never)
    const wrapper = mountOverview({})
    await flushPromises()
    await wrapper.get('[data-testid="update-apply"]').trigger('click')
    await flushPromises()
    expect(appsService.applyCatalogUpdate).toHaveBeenLastCalledWith('app-1', false, 'aaaaaaa1')
    expect(wrapper.find('[data-testid="update-card"]').exists()).toBe(false)
    expect(note(wrapper).text()).toContain(text)
  })

  it('a check that finds nothing removes the old card, and an answer after Retry deploy does not bring it back', async () => {
    const failed = answer({ available: true, deployFailed: true, latestCommit: 'aaaaaaa1', checked: false })
    vi.mocked(appsService.getCatalogUpdate).mockResolvedValue(failed)
    vi.mocked(appsService.applyCatalogUpdate).mockResolvedValue({ operationId: 'op', status: 'Pending' } as never)
    const card = (wrapper: ReturnType<typeof mountOverview>) => wrapper.find('[data-testid="update-card"]')
    const cleared = mountOverview({})
    const retried = mountOverview({})
    await flushPromises()

    let late = (_: never) => {}
    vi.mocked(appsService.getCatalogUpdate).mockReturnValue(new Promise((resolve) => { late = resolve as never }))
    await retried.get('[data-testid="update-check-retry"]').trigger('click')
    await retried.get('[data-testid="update-apply"]').trigger('click')
    await flushPromises()
    expect(note(retried).text()).toContain('Could not check for updates')
    late(failed)
    await flushPromises()
    expect(card(retried).exists()).toBe(false)

    vi.mocked(appsService.getCatalogUpdate).mockResolvedValue(answer({ checked: true }))
    await cleared.get('[data-testid="update-check-retry"]').trigger('click')
    await flushPromises()
    expect(card(cleared).exists()).toBe(false)
    expect(note(cleared).text()).toBe('Up to date')
  })

  it.each([[true, 'Up to date'], [false, 'Could not check for updates'], [null, 'Follows no branch']])('Try again and then Retry deploy keep the text for checked=%s', async (checked, text) => {
    vi.mocked(appsService.getCatalogUpdate).mockResolvedValue(answer({ available: true, deployFailed: true, latestCommit: 'aaaaaaa1', checked: false }))
    vi.mocked(appsService.applyCatalogUpdate).mockResolvedValue({ operationId: 'op', status: 'Pending' } as never)
    const wrapper = mountOverview({})
    await flushPromises()
    vi.mocked(appsService.getCatalogUpdate).mockResolvedValue(answer({ available: true, deployFailed: true, latestCommit: 'aaaaaaa1', checked }))
    await wrapper.get('[data-testid="update-check-retry"]').trigger('click')
    await flushPromises()
    await wrapper.get('[data-testid="update-apply"]').trigger('click')
    await flushPromises()
    expect(note(wrapper).text()).toContain(text)
  })

  it('says that there is nothing to check for an installed app that follows no branch, but not when its updates are stopped', async () => {
    vi.mocked(appsService.getCatalogUpdate).mockResolvedValue(answer({ checked: null }))
    const wrapper = mountOverview({})
    await flushPromises()
    expect(note(wrapper).text()).toBe('Follows no branch, so there are no updates to check')

    vi.mocked(appsService.getCatalogUpdate).mockResolvedValue(answer({ checked: null, paused: true }))
    const paused = mountOverview({})
    await flushPromises()
    expect(note(paused).exists()).toBe(false)
  })

  it('says Up to date, and nothing for an app without a source', async () => {
    vi.mocked(appsService.getCatalogUpdate).mockResolvedValue(answer({ checked: true }))
    const wrapper = mountOverview({})
    await flushPromises()
    expect(note(wrapper).text()).toBe('Up to date')

    vi.mocked(appsService.getCatalogUpdate).mockResolvedValue(answer({ checked: null, installedCommit: null }))
    const uploaded = mountOverview({})
    await flushPromises()
    expect(note(uploaded).exists()).toBe(false)
  })

  it.each([
    ['the server could not reach the source', () => Promise.resolve(answer({ checked: false }))],
    ['the request failed', () => Promise.reject(new Error('502'))],
  ])('offers Try again when %s, and asks the source again', async (_, reply) => {
    vi.mocked(appsService.getCatalogUpdate).mockImplementation(reply as never)
    const wrapper = mountOverview({})
    await flushPromises()
    expect(note(wrapper).text()).toContain('Could not check for updates')
    vi.mocked(appsService.getCatalogUpdate).mockResolvedValue(answer({ checked: true }))
    await wrapper.get('[data-testid="update-check-retry"]').trigger('click')
    await flushPromises()
    expect(appsService.getCatalogUpdate).toHaveBeenLastCalledWith('app-1', true)
    expect(note(wrapper).text()).toBe('Up to date')
  })
})
