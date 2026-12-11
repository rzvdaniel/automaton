// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'

const getBackups = vi.fn()
const restoreApp = vi.fn()
const getBackupStorage = vi.fn().mockResolvedValue({ configured: false })
vi.mock('@/features/install/services/install.service', () => ({ installService: { getBackups: (...a: unknown[]) => getBackups(...a), restoreApp: (...a: unknown[]) => restoreApp(...a), getBackupStorage: () => getBackupStorage() } }))

import AppBackupsTab from './AppBackupsTab.vue'

const backup = { name: 'automaton-20261205T041700Z', createdAt: '2026-12-05T04:17:00Z', sizeBytes: 1, restoreCommand: '', archiveSizeBytes: null, archiveSha256: null,
  apps: [{ id: 'a1', kind: 'web', sizeBytes: 50_000_000 }], warnings: ['a1 keeps files in /var/lib/example'] }
const status = (over = {}) => ({ available: true, triggerAvailable: true, backups: [backup], nextRunAt: '2026-12-06T04:26:00Z', ...over })
const mountIt = () => mount(AppBackupsTab, { props: { appId: 'a1', appName: 'Blog' }, global: { stubs: { RouterLink: { template: '<a><slot /></a>' } } } })

describe('AppBackupsTab', () => {
  beforeEach(() => vi.clearAllMocks())

  it('shows the tiles, the warning and the backups that hold the app', async () => {
    getBackups.mockResolvedValue(status())
    const wrapper = mountIt()
    await flushPromises()
    expect(wrapper.get('[data-testid=tile-last]').text()).toContain('47.7 MB')
    expect(wrapper.get('[data-testid=tile-offsite]').text()).toContain('Not set up')
    expect(wrapper.get('[data-testid=tile-next]').text()).toContain('6 Dec 2026')
    expect(wrapper.get('[data-testid=warnings]').text()).toContain('/var/lib/example')
    expect(wrapper.findAll('[data-testid=restore-open]')).toHaveLength(1)
  })

  it('restores only after the app name is typed, and says what is replaced', async () => {
    getBackups.mockResolvedValueOnce(status()).mockResolvedValue(status({ appRestore: { state: 'succeeded', app: 'a1', backup: backup.name, startedAt: null, finishedAt: '2026-12-05T05:00:00Z', error: null } }))
    restoreApp.mockResolvedValue(undefined)
    vi.useFakeTimers()
    const wrapper = mountIt()
    await flushPromises()
    await wrapper.get('[data-testid=restore-open]').trigger('click')
    expect(wrapper.get('[data-testid=restore-detail]').text()).toContain('A safety backup is taken first')
    expect(wrapper.get('[data-testid=restore-confirm]').attributes('disabled')).toBeDefined()
    await wrapper.get('[data-testid=restore-confirm-input]').setValue('Blog')
    await wrapper.get('[data-testid=restore-confirm]').trigger('click')
    await vi.advanceTimersByTimeAsync(2500)
    await flushPromises()
    vi.useRealTimers()
    expect(restoreApp).toHaveBeenCalledWith('a1', backup.name)
    expect(wrapper.get('[data-testid=restore-result]').text()).toContain('Blog was restored')
  })

  it('says there is nothing to back up for an app with no data', async () => {
    getBackups.mockResolvedValue(status({ backups: [{ ...backup, apps: [] }] }))
    const wrapper = mountIt()
    await flushPromises()
    expect(wrapper.get('[data-testid=no-data]').text()).toContain('no data to back up')
    expect(wrapper.find('[data-testid=restore-open]').exists()).toBe(false)
  })

  it('says an app on another machine is not backed up, and says nothing for an app on this server', async () => {
    getBackups.mockResolvedValue(status({ remoteApps: [{ id: 'a1', name: 'Blog', runner: 'second-box' }] }))
    const remoteWrapper = mountIt()
    await flushPromises()
    expect(remoteWrapper.get('[data-testid=remote-app]').text()).toContain('second-box')
    getBackups.mockResolvedValue(status({ remoteApps: [{ id: 'other', name: 'Notes', runner: 'second-box' }] }))
    const localWrapper = mountIt()
    await flushPromises()
    expect(localWrapper.find('[data-testid=remote-app]').exists()).toBe(false)
  })

  it('hides Restore when the server cannot restore from Studio', async () => {
    getBackups.mockResolvedValue(status({ triggerAvailable: false }))
    const wrapper = mountIt()
    await flushPromises()
    expect(wrapper.find('[data-testid=restore-open]').exists()).toBe(false)
  })
})
