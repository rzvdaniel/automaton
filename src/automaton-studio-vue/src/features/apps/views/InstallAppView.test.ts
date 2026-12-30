// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import Select from 'primevue/select'
import { readFileSync } from 'node:fs'
import InstallAppView from './InstallAppView.vue'
import AppFilterBar from '../components/AppFilterBar.vue'
import { appsService } from '../services/apps.service'
import { runnersService } from '@/features/runners/services/runners.service'
import { actionSchedulesService } from '../services/action-schedules.service'
import { appConnectionsService } from '../services/app-connections.service'
import { adminAppsService } from '@/features/admin/services/adminAppsService'

const push = vi.hoisted(() => vi.fn().mockResolvedValue(undefined))
const toastAdd = vi.hoisted(() => vi.fn())
const routeState = vi.hoisted(() => ({ route: { params: { sourceAppId: 'src-1' } as Record<string, string>, query: {} as Record<string, string> } }))
vi.mock('vue-router', () => ({ useRoute: () => routeState.route, useRouter: () => ({ push, back: vi.fn() }) }))
vi.mock('primevue/usetoast', () => ({ useToast: () => ({ add: toastAdd }) }))
vi.mock('@/features/auth/stores/auth.store', () => ({ useAuthStore: () => ({ user: { roles: ['SysAdmin'] } }) }))
vi.mock('../services/apps.service', () => ({
  appsService: {
    getInstallSource: vi.fn(), getGitInstallSource: vi.fn(), installFromGit: vi.fn(), install: vi.fn(), setSecret: vi.fn(), deployStoredSource: vi.fn(), getDeploymentOperation: vi.fn(),
  },
}))
vi.mock('@/features/runners/services/runners.service', () => ({ runnersService: { list: vi.fn().mockResolvedValue([{ id: 'r1', name: 'Runner', status: 'Online', purpose: 'MachineManagement', applicationProfile: 'MachineManagement' }]) } }))
vi.mock('../utils/deployment-target-runner', () => ({ getDeploymentTargetRunnerOptions: () => [{ label: 'Runner', value: 'r1', disabled: false }] }))
vi.mock('../services/action-schedules.service', () => ({ actionSchedulesService: { create: vi.fn() } }))
vi.mock('@/features/admin/services/adminAppsService', () => ({ adminAppsService: { setPermission: vi.fn() } }))

vi.mock('../services/app-connections.service', () => ({ appConnectionsService: { options: vi.fn(), choose: vi.fn(), get: vi.fn(), decide: vi.fn() } }))

window.matchMedia ??= (() => ({ matches: false, addEventListener: () => {}, removeEventListener: () => {} })) as never

describe('InstallAppView', () => {
  beforeEach(() => { push.mockClear(); toastAdd.mockClear() })
  it('says before installing that the app needs public access and which paths are open, and lets optional secrets stay empty', async () => {
    vi.mocked(appsService.getInstallSource).mockResolvedValue({
      id: 'src-1', name: 'Heartbeat', creatorDisplayName: 'Me',
      application: {
        publicAccess: { level: 'required', reason: 'Your jobs check in from outside.' },
        openPaths: ['/ping/*'],
        secrets: [{ name: 'WEBHOOK_URL', optional: true }],
      },
    })
    const wrapper = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
    await flushPromises()

    const notice = wrapper.get('[data-testid="public-access-notice"]').text()
    expect(notice).toContain('Needs public access.')
    expect(notice).toContain('Your jobs check in from outside.')
    expect(notice).toContain('/ping/*')
    expect(wrapper.text()).toContain('Optional')
    const install = wrapper.findAll('button').find((b) => b.text().startsWith('Install'))!
    expect(install.attributes('disabled')).toBeUndefined()
  })

  describe('an app that needs another one (#2441)', () => {
    const option = { id: 'logs', name: 'VictoriaLogs', owner: 'Ana', suggested: true, summary: 'Search all logs', cannot: 'Write logs', rules: ['GET /select/*'], needsAdministrator: true, canApprove: true, yours: true }
    const view = (rules: string[], audience = 'me') => ({ canUse: [{ name: 'LOGS', app: { audience }, provider: { id: 'logs', name: 'VictoriaLogs', owner: 'Ana' }, summary: 'Search all logs', cannot: 'Write logs', needsAdministrator: true, approvalAllows: rules, fingerprint: 'f' }], usedBy: [] }) as never
    const open = async (options: object[]) => {
      vi.mocked(appsService.getInstallSource).mockResolvedValue({ id: 'src-1', name: 'Log Stats', application: { connections: [{ name: 'LOGS', app: 'victorialogs', offer: 'search' }] } })
      vi.mocked(appsService.install).mockResolvedValue({ id: 'new-9' } as never)
      vi.mocked(appConnectionsService.options).mockResolvedValue(options as never)
      for (const mock of [appConnectionsService.choose, appConnectionsService.decide, appsService.deployStoredSource]) vi.mocked(mock).mockReset().mockResolvedValue(undefined as never)
      const wrapper = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
      await flushPromises()
      return wrapper
    }
    const install = async (wrapper: Awaited<ReturnType<typeof open>>) => {
      await wrapper.findAll('button').find((b) => b.text().startsWith('Install'))!.trigger('click')
      await flushPromises()
      expect(appsService.deployStoredSource).toHaveBeenCalledWith('new-9')
    }

    it('says what it may do, and asks and approves before the first deploy', async () => {
      const wrapper = await open([option])
      const text = wrapper.get('[data-testid="install-connections"]').text()
      for (const part of ['Search all logs', 'Write logs', 'GET /select/*', 'Approve this connection']) expect(text).toContain(part)
      vi.mocked(appConnectionsService.get).mockResolvedValue(view(['GET /select/*']))
      await install(wrapper)
      expect(appConnectionsService.choose).toHaveBeenCalledWith({ app: { id: 'new-9' }, name: 'LOGS' }, 'logs')
      expect(appConnectionsService.decide).toHaveBeenCalledWith(expect.objectContaining({ fingerprint: 'f' }), true)
      expect(vi.mocked(appConnectionsService.decide).mock.invocationCallOrder[0]).toBeLessThan(vi.mocked(appsService.deployStoredSource).mock.invocationCallOrder[0]!)
    })

    it('leaves the request waiting when the offer changed, when unticked and when others decide', async () => {
      const grown = await open([option])
      vi.mocked(appConnectionsService.get).mockResolvedValue(view(['GET /select/*', 'POST /delete']))
      await install(grown)
      expect(appConnectionsService.choose).toHaveBeenCalled()
      expect(appConnectionsService.decide).not.toHaveBeenCalled()
      expect(toastAdd).toHaveBeenCalledWith(expect.objectContaining({ summary: 'Not connected yet: VictoriaLogs' }))

      vi.mocked(appConnectionsService.get).mockResolvedValue(view(['GET /select/*'], 'internet'))
      await install(await open([option]))
      expect(appConnectionsService.decide).not.toHaveBeenCalled()

      vi.mocked(appConnectionsService.get).mockResolvedValue(view(['GET /select/*']))
      const unticked = await open([option])
      await unticked.get('#approve-connection-LOGS').setValue(false)
      await install(unticked)
      expect(appConnectionsService.decide).not.toHaveBeenCalled()

      const others = await open([{ ...option, canApprove: false }])
      expect(others.get('[data-testid="install-connection-who"]').text()).toContain('A system administrator must approve it')
      await install(others)
      expect(appConnectionsService.choose).toHaveBeenCalled()
      expect(appConnectionsService.decide).not.toHaveBeenCalled()
    })

    it('cannot be installed before it shows which app it would use', async () => {
      let answer!: (options: object[]) => void
      vi.mocked(appsService.getInstallSource).mockResolvedValue({ id: 'src-1', name: 'Log Stats', application: { connections: [{ name: 'LOGS', app: 'victorialogs', offer: 'search' }] } })
      vi.mocked(appConnectionsService.options).mockReturnValue(new Promise((resolve) => { answer = resolve as never }))
      const wrapper = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
      await flushPromises()
      const button = () => wrapper.findAll('button').find((b) => b.text().startsWith('Install'))!
      expect(button().attributes('disabled')).toBeDefined()
      answer([option])
      await flushPromises()
      expect(button().attributes('disabled')).toBeUndefined()
    })

    it('approves what was ticked at the click, and still deploys when connecting fails', async () => {
      const wrapper = await open([option])
      await wrapper.get('#approve-connection-LOGS').setValue(false)
      let created!: () => void
      vi.mocked(appsService.install).mockReturnValue(new Promise((resolve) => { created = () => resolve({ id: 'new-9' } as never) }))
      await wrapper.findAll('button').find((b) => b.text().startsWith('Install'))!.trigger('click')
      await wrapper.get('#approve-connection-LOGS').setValue(true)
      created()
      await flushPromises()
      expect(appConnectionsService.choose).toHaveBeenCalled()
      expect(appConnectionsService.decide).not.toHaveBeenCalled()

      const failing = await open([option])
      vi.mocked(appConnectionsService.choose).mockRejectedValue(new Error('gone'))
      await install(failing)
      expect(toastAdd).toHaveBeenCalledWith(expect.objectContaining({ summary: 'Not connected yet: VictoriaLogs' }))
    })

    it('neither chooses nor ticks an app of someone else in advance, whatever its name', async () => {
      const wrapper = await open([{ ...option, yours: false }])
      expect(wrapper.find('#approve-connection-LOGS').exists()).toBe(false)
      wrapper.findAllComponents(Select).find((item) => item.attributes('data-testid') === 'install-connection-choice')!.vm.$emit('update:modelValue', 'logs')
      await flushPromises()
      expect(wrapper.get('[data-testid="install-connections"]').text()).toContain('You do not manage this app')
      expect((wrapper.get('#approve-connection-LOGS').element as HTMLInputElement).checked).toBe(false)
      await install(wrapper)
      expect(appConnectionsService.choose).toHaveBeenCalled()
      expect(appConnectionsService.decide).not.toHaveBeenCalled()
    })

    it('installs without the other app, and chooses none when two could fit', async () => {
      const none = await open([])
      expect(none.get('[data-testid="install-connection-none"]').text()).toContain('victorialogs is not installed')
      await install(none)
      const two = await open([option, { ...option, id: 'other' }])
      await install(two)
      expect(appConnectionsService.choose).not.toHaveBeenCalled()
    })
  })

  it('shows the app README before install, and nothing when the app ships none', async () => {
    vi.mocked(appsService.getInstallSource).mockResolvedValue({ id: 'src-1', name: 'Sample App', readme: '# Sample App\n\nDoes a **sample** job.', application: {} })
    const wrapper = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
    await flushPromises()
    expect(wrapper.get('[data-testid="install-readme"]').html()).toContain('<strong>sample</strong>')

    vi.mocked(appsService.getInstallSource).mockResolvedValue({ id: 'src-1', name: 'Plain', application: {} })
    const plain = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
    await flushPromises()
    expect(plain.find('[data-testid="install-readme"]').exists()).toBe(false)
  })

  it('keeps settings and secrets apart and names the missing required setting until it is filled', async () => {
    vi.mocked(appsService.getInstallSource).mockResolvedValue({
      id: 'src-1', name: 'Ghost',
      application: {
        settings: [{ name: 'GHOST_URL', required: true }, { name: 'SMTP_HOST' }, { name: 'SMTP_PORT', default: '587' }],
        secrets: [{ name: 'SMTP_PASSWORD' }, { name: 'MAILGUN_KEY', optional: true }],
      },
    })
    const wrapper = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
    await flushPromises()
    const install = () => wrapper.findAll('button').find((b) => b.text().startsWith('Install Ghost'))!

    expect(wrapper.find('#settings-GHOST_URL').exists()).toBe(true)
    expect(wrapper.find('#secrets-SMTP_PASSWORD').exists()).toBe(false)
    expect(wrapper.get('[data-testid="install-status"]').text()).toContain('Fill GHOST_URL, SMTP_PASSWORD to install')
    expect(install().attributes('disabled')).toBeDefined()
    expect(wrapper.text()).toContain('SMTP_*')

    await wrapper.findAll('[role="tab"]')[1]!.trigger('click')
    expect(wrapper.find('#settings-GHOST_URL').exists()).toBe(false)
    expect(wrapper.get('#secrets-SMTP_PASSWORD').attributes('type')).toBe('text')
    expect(wrapper.get('#secrets-SMTP_PASSWORD').classes()).toContain('masked')
    await wrapper.get('#secrets-SMTP_PASSWORD').setValue('shh')
    await wrapper.findAll('[role="tab"]')[0]!.trigger('click')
    expect(wrapper.get('[data-testid="install-status"]').text()).toContain('Fill GHOST_URL to install')
    await wrapper.get('#settings-GHOST_URL').setValue('https://blog.example.com')
    expect(wrapper.get('[data-testid="install-status"]').text()).toContain('Required 2 of 2 filled')
    expect(install().attributes('disabled')).toBeUndefined()
  })

  it('keeps a name and a setting typed while the runners are still loading', async () => {
    let loaded!: (runners: never[]) => void
    vi.mocked(runnersService.list).mockReturnValueOnce(new Promise((resolve) => { loaded = resolve as never }))
    vi.mocked(appsService.getInstallSource).mockResolvedValue({ id: 'src-1', name: 'From the manifest', application: { settings: [{ name: 'COLOUR', default: 'blue' }] } })
    vi.mocked(appsService.install).mockResolvedValue({ id: 'new-2' } as never)
    vi.mocked(appsService.deployStoredSource).mockResolvedValue({ operationId: 'op', status: 'Pending' } as never)
    const wrapper = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
    await flushPromises()
    await wrapper.get('#install-name').setValue('My game')
    await wrapper.get('#settings-COLOUR').setValue('green')
    loaded([])
    await flushPromises()
    await wrapper.findAll('button').find((b) => b.text().startsWith('Install'))!.trigger('click')
    await flushPromises()

    expect(appsService.install).toHaveBeenCalledWith('src-1', 'My game', 'r1')
    expect(appsService.setSecret).toHaveBeenCalledWith('new-2', 'COLOUR', 'green')
  })

  it('installs, locks the form, starts the deploy without waiting and opens the app', async () => {
    vi.mocked(appsService.getInstallSource).mockResolvedValue({
      id: 'src-1', name: 'Off-site Backup', creatorDisplayName: 'Me',
      application: {
        settings: [{ name: 'S3_REGION', default: 'us-east-1' }],
        secrets: [{ name: 'S3_SECRET_ACCESS_KEY' }],
        permissions: ['backups:read'],
        schedules: [{ name: 'Nightly', action: 'upload', cron: '30 3 * * *' }],
      },
    })
    vi.mocked(appsService.install).mockResolvedValue({ id: 'new-1' } as never)
    let release!: () => void
    vi.mocked(appsService.deployStoredSource).mockReturnValue(new Promise((resolve) => { release = () => resolve({ operationId: 'op', status: 'Pending' }) }))
    const wrapper = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
    await flushPromises()

    expect(wrapper.find('[data-testid="public-access-notice"]').text()).toContain('Who can open it')
    const install = () => wrapper.findAll('button').find((b) => b.text().startsWith('Install'))!
    expect(install().attributes('disabled')).toBeDefined() // secret still missing
    await wrapper.findAll('[role="tab"]')[1]!.trigger('click')
    await wrapper.find('#secrets-S3_SECRET_ACCESS_KEY').setValue('shh')
    await install().trigger('click')
    await flushPromises()

    expect(wrapper.findAll('button').some((b) => b.text() === 'Installing…')).toBe(true)
    expect(wrapper.get('#install-name').attributes('disabled')).toBeDefined()
    expect(push).not.toHaveBeenCalled()
    release()
    await flushPromises()

    expect(appsService.install).toHaveBeenCalledWith('src-1', 'Off-site Backup', 'r1')
    expect(appsService.setSecret).not.toHaveBeenCalledWith('new-1', 'S3_REGION', expect.anything()) // default is not pinned
    expect(appsService.setSecret).toHaveBeenCalledWith('new-1', 'S3_SECRET_ACCESS_KEY', 'shh')
    expect(adminAppsService.setPermission).toHaveBeenCalledWith('new-1', 'backups:read', true)
    expect(actionSchedulesService.create).toHaveBeenCalledWith(expect.objectContaining({
      applicationId: 'new-1', actionKey: 'upload', scheduleType: 'Cron', cronExpression: '30 3 * * *',
    }))
    expect(appsService.getDeploymentOperation).not.toHaveBeenCalled()
    expect(push).toHaveBeenCalledWith({ name: 'app-editor', params: { id: 'new-1' } })
  })

  it('opens the app with a message naming the failed step when something fails after it exists', async () => {
    vi.mocked(appsService.getInstallSource).mockResolvedValue({ id: 'src-1', name: 'Backup', application: { permissions: ['backups:read'] } })
    vi.mocked(appsService.install).mockResolvedValue({ id: 'new-3' } as never)
    vi.mocked(adminAppsService.setPermission).mockRejectedValueOnce(new Error('nope'))
    const wrapper = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
    await flushPromises()
    await wrapper.findAll('button').find((b) => b.text().startsWith('Install'))!.trigger('click')
    await flushPromises()

    expect(toastAdd).toHaveBeenCalledWith(expect.objectContaining({ detail: expect.stringContaining('Approving the requested permissions failed') }))
    expect(push).toHaveBeenCalledWith({ name: 'app-editor', params: { id: 'new-3' } })
  })

  it('keeps every entry and offers Try again when nothing was created', async () => {
    vi.mocked(appsService.getInstallSource).mockResolvedValue({ id: 'src-1', name: 'Ghost', application: { settings: [{ name: 'GHOST_URL', required: true }] } })
    vi.mocked(appsService.install).mockRejectedValueOnce(new Error('Automaton-Runner-01 is offline'))
    const wrapper = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
    await flushPromises()
    await wrapper.get('#settings-GHOST_URL').setValue('https://blog.example.com')
    await wrapper.get('#install-name').setValue('My blog')
    await wrapper.findAll('button').find((b) => b.text().startsWith('Install'))!.trigger('click')
    await flushPromises()

    expect(wrapper.get('[data-testid="install-error"]').text()).toContain('My blog was not installed. Automaton-Runner-01 is offline')
    expect((wrapper.get('#settings-GHOST_URL').element as HTMLInputElement).value).toBe('https://blog.example.com')
    expect((wrapper.get('#install-name').element as HTMLInputElement).value).toBe('My blog')
    expect(push).not.toHaveBeenCalled()

    vi.mocked(appsService.install).mockResolvedValueOnce({ id: 'new-4' } as never)
    vi.mocked(appsService.deployStoredSource).mockResolvedValue({ operationId: 'op', status: 'Pending' })
    await wrapper.findAll('button').find((b) => b.text() === 'Try again')!.trigger('click')
    await flushPromises()
    expect(push).toHaveBeenCalledWith({ name: 'app-editor', params: { id: 'new-4' } })
  })

  it('installs a private Git source with the saved token by name and says so', async () => {
    const commit = 'a'.repeat(40)
    routeState.route = { params: {}, query: { repo: 'o/priv', commit, private: '1' } }
    vi.mocked(appsService.getGitInstallSource).mockResolvedValue({ id: '', name: 'Game', git: { repo: 'o/priv', folder: '', commit }, application: {} })
    vi.mocked(appsService.installFromGit).mockResolvedValue({ id: 'new-3' } as never)
    vi.mocked(appsService.deployStoredSource).mockResolvedValue({ operationId: 'op', status: 'Pending' })
    const wrapper = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
    await flushPromises()

    expect(wrapper.find('[data-testid="install-private"]').text()).toContain('GIT_ACCESS_TOKEN')
    await wrapper.findAll('button').find((b) => b.text().startsWith('Install'))!.trigger('click')
    await flushPromises()
    expect(appsService.installFromGit).toHaveBeenCalledWith({ repo: 'o/priv', folder: '', commit, tokenSecret: 'GIT_ACCESS_TOKEN' }, 'Game', 'r1')
    routeState.route = { params: { sourceAppId: 'src-1' }, query: {} }
  })

  it('installs from a pinned Git source, shows where it comes from and never calls the store install', async () => {
    const commit = 'a'.repeat(40)
    routeState.route = { params: {}, query: { repo: 'o/apps', folder: 'm/backup', commit } }
    vi.mocked(appsService.getGitInstallSource).mockResolvedValue({
      id: '', name: 'Backup', git: { repo: 'o/apps', folder: 'm/backup', commit }, application: { permissions: ['backups:read'] },
    })
    vi.mocked(appsService.installFromGit).mockResolvedValue({ id: 'new-2' } as never)
    vi.mocked(appsService.deployStoredSource).mockResolvedValue({ operationId: 'op', status: 'Pending' })
    vi.mocked(appsService.install).mockClear()
    const wrapper = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
    await flushPromises()

    expect(appsService.getGitInstallSource).toHaveBeenCalledWith({ repo: 'o/apps', folder: 'm/backup', commit })
    expect(wrapper.text()).toContain('o/apps')
    expect(wrapper.text()).toContain('a'.repeat(12))
    expect(wrapper.text()).toContain('backups:read')
    await wrapper.findAll('button').find((b) => b.text().startsWith('Install'))!.trigger('click')
    await flushPromises()

    expect(appsService.installFromGit).toHaveBeenCalledWith({ repo: 'o/apps', folder: 'm/backup', commit }, 'Backup', 'r1')
    expect(appsService.install).not.toHaveBeenCalled()
    expect(adminAppsService.setPermission).toHaveBeenCalledWith('new-2', 'backups:read', true)
    routeState.route = { params: { sourceAppId: 'src-1' }, query: {} }
  })

  it('never autofills the filter box and clears it when the tab changes', async () => {
    vi.mocked(appsService.getInstallSource).mockResolvedValue({
      id: 'src-1', name: 'Ghost',
      application: {
        settings: [{ name: 'GHOST_URL', required: true }, { name: 'SMTP_HOST' }],
        secrets: [{ name: 'SMTP_PASSWORD' }],
      },
    })
    const wrapper = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
    await flushPromises()

    const filter = wrapper.get('[data-testid="install-filter"]')
    expect(filter.attributes('type')).toBe('search')
    expect(filter.attributes('autocomplete')).toBe('off')
    expect(filter.attributes('name')).toBe('install-app-filter')

    await filter.setValue('ghost')
    expect((wrapper.get('[data-testid="install-filter"]').element as HTMLInputElement).value).toBe('ghost')
    await wrapper.findAll('[role="tab"]')[1]!.trigger('click')
    expect((wrapper.get('[data-testid="install-filter"]').element as HTMLInputElement).value).toBe('')
    expect(wrapper.find('#secrets-SMTP_PASSWORD').exists()).toBe(true)
  })

  it('masks secrets with CSS, never renders a password input and keeps the filter empty on the Secrets tab', async () => {
    vi.mocked(appsService.getInstallSource).mockResolvedValue({
      id: 'src-1', name: 'Vault', creatorDisplayName: 'Me',
      application: { settings: [{ name: 'DOMAIN' }], secrets: [{ name: 'ADMIN_TOKEN' }] },
    })
    vi.mocked(appsService.install).mockResolvedValue({ id: 'new-1' } as never)
    vi.mocked(appsService.deployStoredSource).mockResolvedValue({ operationId: 'op', status: 'Pending' })
    const wrapper = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
    await flushPromises()
    await wrapper.findAll('[role="tab"]')[1]!.trigger('click')

    expect(wrapper.find('input[type="password"]').exists()).toBe(false)
    const box = wrapper.get('#secrets-ADMIN_TOKEN')
    expect(box.attributes('autocomplete')).toBe('off')
    expect(box.attributes('spellcheck')).toBe('false')
    expect(box.classes()).toContain('masked')
    expect((wrapper.get('[data-testid="install-filter"]').element as HTMLInputElement).value).toBe('')

    await box.setValue('s3cr3t')
    await wrapper.get('button[aria-label="Show ADMIN_TOKEN"]').trigger('click')
    expect(wrapper.get('#secrets-ADMIN_TOKEN').classes()).not.toContain('masked')
    expect(wrapper.find('input[type="password"]').exists()).toBe(false)

    await wrapper.get('button[aria-label="Hide ADMIN_TOKEN"]').trigger('click')
    expect(wrapper.get('#secrets-ADMIN_TOKEN').classes()).toContain('masked')
    await wrapper.findAll('button').find((b) => b.text().startsWith('Install'))!.trigger('click')
    await flushPromises()
    expect(appsService.setSecret).toHaveBeenCalledWith('new-1', 'ADMIN_TOKEN', 's3cr3t')
  })

  it('uses the shared filter bar with chips and counts, and compact value boxes beside a full-size name box', async () => {
    vi.mocked(appsService.getInstallSource).mockResolvedValue({
      id: 'src-1', name: 'Ghost',
      application: {
        settings: [{ name: 'GHOST_URL', required: true }, { name: 'SMTP_HOST' }],
        secrets: [{ name: 'SMTP_PASSWORD', optional: true }],
      },
    })
    const wrapper = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
    await flushPromises()

    expect(wrapper.findComponent(AppFilterBar).exists()).toBe(true)
    expect(wrapper.get('[data-testid="install-filter"]').attributes('placeholder')).toBe('Filter settings')
    expect(wrapper.find('.apps-search .pi-search').exists()).toBe(true)
    const chips = () => wrapper.findAll('.apps-pill').map((chip) => chip.text())
    expect(chips()).toEqual(['All 2', 'Required 1', 'Filled 0'])
    await wrapper.findAll('.apps-pill')[1]!.trigger('click')
    expect(wrapper.findAll('.value-box')).toHaveLength(1)
    expect(wrapper.findAll('.apps-pill')[1]!.attributes('aria-pressed')).toBe('true')

    expect(wrapper.get('#install-name').classes()).not.toContain('value-box')
    const style = readFileSync('src/features/apps/views/InstallAppView.vue', 'utf8')
    expect(style).toMatch(/input\.value-box\) \{[^}]*height: 32px[^}]*font-size: 13px/)

    await wrapper.findAll('[role="tab"]')[1]!.trigger('click')
    await wrapper.findAll('.apps-pill')[0]!.trigger('click')
    expect(wrapper.get('[data-testid="install-filter"]').attributes('placeholder')).toBe('Filter secrets')
    expect(wrapper.findAll('.apps-pill').map((chip) => chip.text())).toEqual(['All 1', 'Required 0', 'Filled 0'])
    expect(wrapper.get('#secrets-SMTP_PASSWORD').classes()).toContain('value-box')
  })

  it('says what the filter hid and brings every row back when it is cleared', async () => {
    vi.mocked(appsService.getInstallSource).mockResolvedValue({
      id: 'src-1', name: 'Ghost',
      application: {
        settings: [{ name: 'GHOST_URL', required: true }, { name: 'SMTP_HOST' }],
      },
    })
    const wrapper = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
    await flushPromises()
    expect(wrapper.text()).not.toContain('Nothing matches.')

    await wrapper.get('[data-testid="install-filter"]').setValue('zzz')
    expect(wrapper.get('[data-testid="install-empty"]').text()).toContain("No settings match 'zzz'")
    expect(wrapper.get('[data-testid="clear-filter"]').text()).toBe('Clear filter')
    expect(wrapper.find('#settings-GHOST_URL').exists()).toBe(false)

    await wrapper.get('[data-testid="clear-filter"]').trigger('click')
    expect(wrapper.find('#settings-GHOST_URL').exists()).toBe(true)
    expect(wrapper.find('#settings-SMTP_HOST').exists()).toBe(true)
    expect(wrapper.find('[data-testid="install-empty"]').exists()).toBe(false)
  })

  it('shows permissions and schedules in an Access tab, and no Access tab when there are none', async () => {
    vi.mocked(appsService.getInstallSource).mockResolvedValue({
      id: 'src-1', name: 'Release Keeper',
      application: {
        settings: [{ name: 'GHOST_URL' }],
        secrets: [{ name: 'SMTP_PASSWORD', optional: true }],
        permissions: ['notify:email'],
        schedules: [
          { name: 'Morning', action: 'send', cron: '0 9 * * *' },
          { name: 'Evening', action: 'send', intervalSeconds: 3600 },
        ],
      },
    })
    const wrapper = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
    await flushPromises()

    const tabs = wrapper.findAll('[role="tab"]')
    expect(tabs).toHaveLength(3)
    expect(tabs[2]!.text()).toContain('Access')
    expect(tabs[2]!.text()).toContain('3')
    expect(wrapper.find('#approve-permissions').exists()).toBe(false)

    await tabs[2]!.trigger('click')
    expect(wrapper.text()).toContain('notify:email')
    expect(wrapper.text()).toContain('Morning')
    expect(wrapper.text()).toContain('Evening')
    expect(wrapper.find('#approve-permissions').exists()).toBe(true)
    expect(wrapper.find('#settings-GHOST_URL').exists()).toBe(false)
    expect(wrapper.find('[data-testid="install-filter"]').exists()).toBe(false)

    await wrapper.get('#approve-permissions').setValue(false)
    expect(wrapper.get('[data-testid="install-status"]').text()).toContain('Permissions need approval: notify:email')

    vi.mocked(appsService.getInstallSource).mockResolvedValue({
      id: 'src-1', name: 'Plain',
      application: { settings: [{ name: 'GHOST_URL' }], secrets: [{ name: 'SMTP_PASSWORD', optional: true }] },
    })
    const plain = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
    await flushPromises()
    expect(plain.findAll('[role="tab"]')).toHaveLength(2)
    expect(plain.text()).not.toContain('Access')
  })

  it('links the docs at the pinned commit for a catalog app and the repository when there is no README', async () => {
    const commit = 'b'.repeat(40)
    routeState.route = { params: {}, query: { repo: 'o/apps', folder: 'm/backup', commit } }
    vi.mocked(appsService.getGitInstallSource).mockResolvedValue({
      id: '', name: 'Backup', readme: '# Backup\n\nDoes a job.',
      git: { repo: 'o/apps', folder: 'm/backup', commit }, application: {},
    })
    const wrapper = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
    await flushPromises()

    const readmeUrl = `https://github.com/o/apps/blob/${commit}/m/backup/docs/README.md`
    expect(wrapper.get('[data-testid="install-docs-header"]').attributes('href')).toBe(readmeUrl)
    expect(wrapper.get('[data-testid="install-docs-about"]').attributes('href')).toBe(readmeUrl)
    expect(wrapper.get('[data-testid="install-docs-about"]').text()).toBe('README on GitHub ↗')
    expect(wrapper.get('[data-testid="install-docs-header"]').attributes('target')).toBe('_blank')

    vi.mocked(appsService.getGitInstallSource).mockResolvedValue({
      id: '', name: 'Backup', git: { repo: 'o/apps', folder: 'm/backup', commit }, application: {},
    })
    const folder = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
    await flushPromises()
    const folderUrl = `https://github.com/o/apps/tree/${commit}/m/backup`
    expect(folder.get('[data-testid="install-docs-header"]').attributes('href')).toBe(folderUrl)
    expect(folder.get('[data-testid="install-docs-about"]').attributes('href')).toBe(folderUrl)
    routeState.route = { params: { sourceAppId: 'src-1' }, query: {} }

    vi.mocked(appsService.getInstallSource).mockResolvedValue({ id: 'src-1', name: 'Plain', application: {} })
    const plain = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
    await flushPromises()
    expect(plain.find('[data-testid="install-docs-header"]').exists()).toBe(false)
    expect(plain.find('[data-testid="install-docs-about"]').exists()).toBe(false)
  })

  it('puts field help behind an info button only when the field has help', async () => {
    vi.mocked(appsService.getInstallSource).mockResolvedValue({
      id: 'src-1', name: 'Vault',
      application: { settings: [{ name: 'DOMAIN', description: 'The full HTTPS address of this app.' }, { name: 'PLAIN' }] },
    })
    const wrapper = mount(InstallAppView, { global: { plugins: [PrimeVue], stubs: { RouterLink: true } } })
    await flushPromises()
    expect(wrapper.findAll('[data-testid="info-button"]')).toHaveLength(1)
    expect(wrapper.get('[data-testid="info-button"]').attributes('aria-label')).toBe('About DOMAIN')
  })
})
