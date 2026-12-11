// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import BackupsPanel from './BackupsPanel.vue'
import { installService } from '../services/install.service'

import { appsService } from '@/features/apps/services/apps.service'
import type { BackupResults } from '../types/install.types'

vi.mock('../services/install.service', () => ({ installService: { getBackups: vi.fn(), startBackup: vi.fn(), getRestoreCheck: vi.fn().mockRejectedValue(new Error('none')), getBackupStorage: vi.fn(), getBackupResults: vi.fn() } }))
vi.mock('@/features/apps/services/apps.service', () => ({ appsService: { getApps: vi.fn(), getCatalog: vi.fn() } }))

const RouterLinkStub = { props: ['to'], template: '<a :data-to="JSON.stringify(to)"><slot /></a>' }
const mountPanel = () => mount(BackupsPanel, { global: { plugins: [PrimeVue], stubs: { RouterLink: RouterLinkStub } } })

const catalog = (apps: unknown[] = []) => vi.mocked(appsService.getCatalog).mockResolvedValue({ apps } as never)

describe('BackupsPanel', () => {
  beforeEach(() => { vi.mocked(installService.getBackups).mockReset(); vi.mocked(installService.getBackupStorage).mockRejectedValue(new Error('none')); vi.mocked(installService.getBackupResults).mockRejectedValue(new Error('none')); vi.mocked(appsService.getCatalog).mockReset(); catalog() })

  it('shows the last, next and offsite tiles and points to the Backups tab of an app for restoring one app', async () => {
    vi.mocked(appsService.getApps).mockResolvedValueOnce([
      { id: 'a1', name: 'Nightly copy to S3' }, { id: 'a2', name: 'Notes' },
    ] as never)
    vi.mocked(installService.getBackupStorage).mockResolvedValue({ configured: true, bucket: 'my-backups', endpoint: 'https://x', region: 'auto', accessKeySet: true, secretKeySet: true, keep: 7 })
    vi.mocked(installService.getBackupResults).mockResolvedValue({ runners: [], server: null, unreported: [] })
    vi.mocked(installService.getBackups).mockResolvedValueOnce({
      available: true, lastAttemptAt: new Date().toISOString(), lastSuccessAt: new Date().toISOString(), lastError: null,
      keep: 7, directory: null, backupNowCommand: 'sudo bash backup.sh', backupRecipient: null, backupKeyCommand: '', backups: [],
    })
    const wrapper = mountPanel()
    await flushPromises()

    expect(wrapper.get('[data-test=tile-last]').text()).toContain('Less than an hour ago')
    expect(wrapper.get('[data-test=tile-next]').text()).toContain('every night')
    expect(wrapper.get('[data-test=tile-offsite]').text()).toContain('my-backups')
    await wrapper.get('[data-test=tab-history]').trigger('click')
    expect(wrapper.get('[data-test=app-restore]').text()).toContain('To restore one app, open it and go to Backups.')
    expect(wrapper.find('[data-test=app-search]').exists()).toBe(false)
  })

  it('warns while no storage is set and lists problem machines first', async () => {
    vi.mocked(installService.getBackupStorage).mockResolvedValue({ configured: false, bucket: null, endpoint: null, region: null, accessKeySet: false, secretKeySet: false, keep: 7 })
    vi.mocked(installService.getBackupResults).mockResolvedValue({ runners: [
      { runnerId: 'r1', runnerName: 'main', startedAtUtc: new Date().toISOString(), finishedAtUtc: new Date().toISOString(), outcome: 'succeeded', where: 'this machine only', apps: 1, bytesAdded: 2048, seconds: 3, errors: [], offSite: false },
      { runnerId: 'r2', runnerName: 'second', startedAtUtc: new Date().toISOString(), finishedAtUtc: new Date().toISOString(), outcome: 'failed', where: 'this machine only', apps: 1, bytesAdded: 0, seconds: 1, errors: ['offline'], offSite: false },
    ], server: null, unreported: [] })
    vi.mocked(appsService.getApps).mockResolvedValueOnce([])
    vi.mocked(installService.getBackups).mockResolvedValueOnce({
      available: true, lastAttemptAt: null, lastSuccessAt: null, lastError: null,
      keep: 7, directory: null, backupNowCommand: 'x', backupRecipient: null, backupKeyCommand: '', backups: [],
    })
    const wrapper = mountPanel()
    await flushPromises()

    expect(wrapper.get('[data-test=tile-offsite]').text()).toContain('Not set up')
    expect(wrapper.get('[data-test=problem-offsite]').text()).toContain('Backups are on the same machine')
    const rows = wrapper.findAll('[data-test=machine-row]')
    expect(rows).toHaveLength(2)
    expect(rows[0]!.text()).toContain('second')
    expect(wrapper.get('[data-test=problem-machine]').text()).toContain('second was not backed up')
  })

  const notAllowed = 'this machine only; the storage access is sent only to Runners a system administrator owns or allowed'
  const now = () => new Date().toISOString()
  const run = (name: string, offSite: boolean, where = 'this machine and the storage') => ({
    runnerId: name, runnerName: name, startedAtUtc: now(), finishedAtUtc: now(), outcome: 'succeeded', where, apps: 1, bytesAdded: 2048, seconds: 3, errors: [], offSite,
  })
  const archive = (outcome: string, offSite: boolean) => ({ finishedAtUtc: now(), outcome, archive: 'a', message: outcome === 'failed' ? 'Access denied' : null, offSite })

  async function mountWithStorage(results: BackupResults) {
    vi.mocked(installService.getBackupStorage).mockResolvedValue({ configured: true, bucket: 'my-backups', endpoint: 'https://x', region: 'auto', accessKeySet: true, secretKeySet: true, keep: 14 })
    vi.mocked(installService.getBackupResults).mockResolvedValue(results)
    vi.mocked(appsService.getApps).mockResolvedValueOnce([])
    vi.mocked(installService.getBackups).mockResolvedValueOnce({
      available: true, lastAttemptAt: now(), lastSuccessAt: now(), lastError: null, keep: 7, directory: null,
      backupNowCommand: 'x', backupRecipient: null, backupKeyCommand: null, backups: [],
    })
    const wrapper = mountPanel()
    await flushPromises()
    return { wrapper, tile: wrapper.get('[data-test=tile-offsite]').text() }
  }

  it('says all up to date only when every machine and the server backup are off-site', async () => {
    const { wrapper, tile } = await mountWithStorage({ runners: [run('main', true)], unreported: [], server: archive('succeeded', true) })
    expect(tile).toContain('All up to date')
    expect(wrapper.get('[data-test=machine-row]').text()).toContain('Local + off-site')
  })

  it('does not claim an off-site copy for a Runner that may not receive the storage', async () => {
    const { wrapper, tile } = await mountWithStorage({ runners: [run('main', true), run('other', false, notAllowed)], unreported: [], server: archive('succeeded', true) })
    expect(tile).toContain('1 of 2 machines up to date')
    const row = wrapper.findAll('[data-test=machine-row]').find((item) => item.text().includes('other'))!
    expect(row.text()).toContain('On this machine only')
    expect(row.text()).not.toContain('off-site')
  })

  it('does not claim all up to date when the server backup upload failed', async () => {
    const { wrapper, tile } = await mountWithStorage({ runners: [run('main', true)], unreported: [], server: archive('failed', false) })
    expect(tile).not.toContain('All up to date')
    expect(wrapper.get('[data-test=problem-server-copy]').text()).toContain('Access denied')
  })

  it('lists an existing machine without a result as not backed up', async () => {
    const { wrapper, tile } = await mountWithStorage({ runners: [run('main', true)], unreported: [{ runnerId: 'n', runnerName: 'new-box' }], server: archive('succeeded', true) })
    expect(tile).toContain('1 of 2 machines up to date')
    expect(wrapper.findAll('[data-test=machine-row]')[0]!.text()).toContain('new-box')
    expect(wrapper.get('[data-test=problem-machine]').text()).toContain('new-box was not backed up')
  })

  it('does not claim an off-site copy before anything reported', async () => {
    const { tile } = await mountWithStorage({ runners: [], server: null, unreported: [] })
    expect(tile).toContain('No copy reported yet')
    expect(tile).not.toContain('All up to date')
  })

  it('lists backups with the command to restore each one on the server', async () => {
    vi.mocked(installService.getBackups).mockResolvedValueOnce({
      available: true,
      lastAttemptAt: new Date().toISOString(),
      lastSuccessAt: new Date().toISOString(),
      lastError: null,
      keep: 7,
      directory: '/opt/automaton-server/backups/nightly',
      backupNowCommand: 'sudo bash /opt/automaton-server/backup.sh',
      backupRecipient: 'age1recipient',
      backupKeyCommand: 'sudo cat /etc/automaton/secrets/backup-key',
      backupKeyRemoveCommand: 'sudo rm /etc/automaton/secrets/backup-key',
      backups: [{
        name: 'automaton-20261101T031000Z',
        createdAt: '2026-11-01T03:10:00Z',
        sizeBytes: 2 * 1024 * 1024,
        restoreCommand: 'sudo bash /opt/automaton-server/restore.sh automaton-20261101T031000Z',
        archiveSizeBytes: 1024,
        archiveSha256: 'abcd',
      }],
    })
    vi.mocked(appsService.getApps).mockResolvedValueOnce([])
    const wrapper = mountPanel()
    await flushPromises()

    expect(wrapper.text()).toContain('History (1)')
    expect(wrapper.text()).not.toContain('restore.sh')
    await wrapper.get('[data-test=tab-history]').trigger('click')
    expect(wrapper.text()).toContain('1 Nov 2026')
    expect(wrapper.text()).not.toContain('Encrypted')
    expect(wrapper.find('[data-test=restore-detail]').exists()).toBe(false)
    await wrapper.get('[data-test=backup-row]').trigger('click')
    expect(wrapper.get('[data-test=restore-detail]').text()).toContain('replaces the database and keys')
    expect(wrapper.text()).toContain('sudo bash /opt/automaton-server/restore.sh automaton-20261101T031000Z')
    expect(wrapper.text()).toContain('2.0 MB')
    await wrapper.get('[data-test=tab-overview]').trigger('click')
    expect(wrapper.text()).toContain('sudo bash /opt/automaton-server/backup.sh')
    expect(wrapper.text()).toContain('age1recipient')
    expect(wrapper.text()).toContain('sudo cat /etc/automaton/secrets/backup-key')
    expect(wrapper.text()).toContain('sudo rm /etc/automaton/secrets/backup-key')
    expect(wrapper.find('[data-test="backup-key-on-server"]').exists()).toBe(true)
    expect(wrapper.text()).not.toContain('older than')
  })

  it('says the private key is kept off the server when the host reports none', async () => {
    vi.mocked(installService.getBackups).mockResolvedValueOnce({
      available: true, lastAttemptAt: new Date().toISOString(), lastSuccessAt: new Date().toISOString(), lastError: null, keep: 7,
      directory: '/opt/automaton-server/backups/nightly', backupNowCommand: 'sudo bash /opt/automaton-server/backup.sh',
      backupRecipient: 'age1recipient', backupKeyCommand: null, backups: [],
    })
    vi.mocked(appsService.getApps).mockResolvedValueOnce([])
    const wrapper = mountPanel()
    await flushPromises()

    expect(wrapper.get('[data-test=tile-key]').text()).toContain('Off this server')
    expect(wrapper.find('[data-test="backup-key-on-server"]').exists()).toBe(false)
    expect(wrapper.text()).not.toContain('sudo cat')
  })

  it('explains how to enable backups when the server has none set up', async () => {
    vi.mocked(installService.getBackups).mockResolvedValueOnce({
      available: false, lastAttemptAt: null, lastSuccessAt: null, lastError: null, keep: 0, directory: null,
      backupNowCommand: 'sudo bash /opt/automaton-server/backup.sh', backups: [],
      backupRecipient: null, backupKeyCommand: 'sudo cat /etc/automaton/secrets/backup-key',
    })
    vi.mocked(appsService.getApps).mockResolvedValueOnce([])
    const wrapper = mountPanel()
    await flushPromises()

    expect(wrapper.text()).toContain('Nightly backups are not set up on this server yet')
  })

  it('does not match the Offsite Backup app by its name', async () => {
    vi.mocked(appsService.getApps).mockResolvedValueOnce([{ id: 'a1', name: 'Offsite Backup' }] as never)
    vi.mocked(installService.getBackups).mockResolvedValueOnce({
      available: true, lastAttemptAt: null, lastSuccessAt: null, lastError: null,
      keep: 7, directory: null, backupNowCommand: 'x', backupRecipient: null, backupKeyCommand: '', backups: [],
    })
    const wrapper = mountPanel()
    await flushPromises()

    expect(wrapper.get('[data-test=tile-offsite]').text()).toContain('Not set up')
    expect(wrapper.get('[data-test=tile-key]').text()).toContain('Not set up')
    expect(wrapper.get('[data-test=tile-key]').text()).not.toContain('Off this server')
  })

  it('shows the real next backup time and starts a backup from the button', async () => {
    vi.useFakeTimers()
    vi.mocked(appsService.getApps).mockResolvedValue([])
    const base = {
      available: true, lastSuccessAt: '2026-11-01T03:10:00Z', lastError: null, keep: 7, directory: null,
      backupNowCommand: 'x', backupRecipient: null, backupKeyCommand: '', backups: [],
      nextRunAt: '2099-01-02T03:25:00Z', triggerAvailable: true,
    }
    vi.mocked(installService.getBackups)
      .mockResolvedValueOnce({ ...base, lastAttemptAt: '2026-11-01T03:10:00Z' })
      .mockResolvedValue({ ...base, lastAttemptAt: '2026-11-02T10:00:00Z' })
    vi.mocked(installService.startBackup).mockResolvedValue()
    const wrapper = mountPanel()
    await flushPromises()

    expect(wrapper.get('[data-test=tile-next]').text()).toContain('2 Jan 2099')
    expect(wrapper.get('[data-test=tile-next]').text()).not.toContain('About')
    await wrapper.get('[data-test=back-up-now]').trigger('click')
    await vi.advanceTimersByTimeAsync(5000)
    await flushPromises()

    expect(installService.startBackup).toHaveBeenCalledTimes(1)
    expect(installService.getBackups).toHaveBeenCalledTimes(2)
    expect(wrapper.find('[data-test=backup-requested]').exists()).toBe(false)
    vi.useRealTimers()
  })

  it('falls back to the command when the server cannot start backups', async () => {
    vi.mocked(appsService.getApps).mockResolvedValueOnce([])
    vi.mocked(installService.getBackups).mockResolvedValueOnce({
      available: true, lastAttemptAt: null, lastSuccessAt: null, lastError: null, keep: 7, directory: null,
      backupNowCommand: 'sudo bash backup.sh', backupRecipient: null, backupKeyCommand: '', backups: [], triggerAvailable: false,
    })
    const wrapper = mountPanel()
    await flushPromises()

    expect(wrapper.find('[data-test=back-up-now]').exists()).toBe(false)
    expect(wrapper.text()).toContain('sudo bash backup.sh')
  })

  it('flags a backup with no archive and shows backup warnings first', async () => {
    vi.mocked(appsService.getApps).mockResolvedValueOnce([])
    vi.mocked(installService.getBackups).mockResolvedValueOnce({
      available: true, lastAttemptAt: null, lastSuccessAt: new Date().toISOString(), lastError: null, keep: 7, directory: null,
      backupNowCommand: 'x', backupRecipient: null, backupKeyCommand: null, warnings: ['App data may be missing'],
      backups: [{ name: 'b', createdAt: '2026-11-01T03:10:00Z', sizeBytes: 1024, restoreCommand: 'r', archiveSizeBytes: null, archiveSha256: null }],
    })
    const wrapper = mountPanel()
    await flushPromises()

    expect(wrapper.get('[data-test=problem-warning]').text()).toContain('App data may be missing')
    await wrapper.get('[data-test=tab-history]').trigger('click')
    expect(wrapper.get('[data-test=backup-list]').text()).toContain('No archive')
  })

  it('shows one card for uncovered app files and keeps other warnings', async () => {
    vi.mocked(appsService.getApps).mockResolvedValueOnce([])
    vi.mocked(installService.getBackups).mockResolvedValueOnce({
      available: true, lastAttemptAt: null, lastSuccessAt: new Date().toISOString(), lastError: null, keep: 7, directory: null,
      backupNowCommand: 'x', backupRecipient: null, backupKeyCommand: null,
      warnings: [
        'App blog keeps files in /var/lib/ghost/extra, which the backup does not cover.',
        'App notes keeps files in its container layer, which the backup does not cover.',
        'App blog keeps files in /var/lib/ghost/extra, which the backup does not cover.',
        'The database dump shrank by more than half since the previous backup.',
      ],
      backups: [],
    })
    const wrapper = mountPanel()
    await flushPromises()

    const card = wrapper.get('[data-test=problem-uncovered]')
    expect(wrapper.findAll('[data-test=problem-uncovered]')).toHaveLength(1)
    expect(card.text()).toContain('The backup does not cover some app files')
    expect(card.text()).toContain('blog: /var/lib/ghost/extra')
    expect(card.text()).toContain('notes: files inside its container')
    expect(card.text().match(/blog:/g)).toHaveLength(1)
    expect(wrapper.get('[data-test=problem-warning]').text()).toContain('database dump shrank')
  })

  it('lists apps on other machines, and nothing when there are none', async () => {
    const base = { available: true, lastAttemptAt: null, lastSuccessAt: null, lastError: null, keep: 7, directory: null, backupNowCommand: 'x', backupRecipient: null, backupKeyCommand: null, backups: [] }
    vi.mocked(installService.getBackups).mockResolvedValue({ ...base, warnings: ['App Blog runs on another machine (Runner box-2), so the backup does not cover its data.'], remoteApps: [{ id: 'a1', name: 'Blog', runner: 'box-2' }] })
    const wrapper = mountPanel()
    await flushPromises()
    expect(wrapper.get('[data-test=problem-remote]').text()).toContain('Blog (Runner box-2)')
    expect(wrapper.findAll('[data-test=problem-warning]')).toHaveLength(0)
    vi.mocked(installService.getBackups).mockResolvedValue({ ...base, remoteApps: [] })
    const empty = mountPanel()
    await flushPromises()
    expect(empty.find('[data-test=problem-remote]').exists()).toBe(false)
  })

  it('shows the key card with copy boxes for each command', async () => {
    vi.mocked(appsService.getApps).mockResolvedValueOnce([])
    vi.mocked(installService.getBackups).mockResolvedValueOnce({
      available: true, lastAttemptAt: null, lastSuccessAt: new Date().toISOString(), lastError: null, keep: 7, directory: null,
      backupNowCommand: 'x', backupRecipient: 'age1abc', backupKeyCommand: 'sudo cat k', backupKeyRemoveCommand: 'sudo rm k', backups: [],
    })
    const wrapper = mountPanel()
    await flushPromises()

    expect(wrapper.get('[data-test=backup-key-on-server]').findAll('button.copy-command__button')).toHaveLength(3)
  })
})
