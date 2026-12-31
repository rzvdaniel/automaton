// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'

const getCatalog = vi.fn()
const getCatalogSources = vi.fn()
const resolveGitUrl = vi.fn()
const getCatalogUpdate = vi.fn()
const applyCatalogUpdate = vi.fn()
const push = vi.fn()
const replace = vi.fn()
const routeQuery = vi.hoisted(() => ({ value: {} as Record<string, string> }))
const roles = vi.hoisted(() => ({ value: [] as string[] }))
vi.mock('@/features/auth/stores/auth.store', () => ({ useAuthStore: () => ({ user: { roles: roles.value } }) }))
vi.mock('../services/apps.service', () => ({ appsService: { getCatalogSources: (...a: unknown[]) => getCatalogSources(...a), getCatalog: (...a: unknown[]) => getCatalog(...a), resolveGitUrl: (...a: unknown[]) => resolveGitUrl(...a), getCatalogUpdate: (...a: unknown[]) => getCatalogUpdate(...a), applyCatalogUpdate: (...a: unknown[]) => applyCatalogUpdate(...a) } }))
const listSecrets = vi.hoisted(() => vi.fn())
vi.mock('@/features/settings/services/personalSecrets.service', () => ({ personalSecretsService: { list: () => listSecrets() } }))
vi.mock('vue-router', async () => ({ ...(await vi.importActual<object>('vue-router')), useRouter: () => ({ push, replace }), useRoute: () => ({ query: routeQuery.value }) }))

import source from './CatalogPanel.vue?raw'
import { readFileSync } from 'node:fs'
import PrimeVue from 'primevue/config'
import ToastService from 'primevue/toastservice'
import CatalogPanel from './CatalogPanel.vue'

const RouterLink = { props: ['to'], template: '<a class="link" :data-to="JSON.stringify(to)"><slot /></a>' }
const pageFamily = readFileSync('src/assets/styles/page-family.css', 'utf8')
const entry = { id: 'backup', name: 'Off-site Backup', summary: 'Copies backups away', category: 'Maintenance', repo: 'o/apps', folder: 'm/backup', commit: '0123456789abcdef0123456789abcdef01234567', minServerVersion: '0.2.31', permissions: ['backups:read'], requiresNewerServer: false, installedAppId: null, sourceId: 'official', sourceName: 'Official', customSource: false }
const mountPanel = () => mount(CatalogPanel, { attachTo: document.body, global: { plugins: [PrimeVue, ToastService], stubs: { RouterLink, CatalogSources: { template: '<div class="sources-stub" />' } } } })
const button = (label: string) => document.body.querySelector<HTMLButtonElement>(`button[aria-label="${label}"]`) ?? Array.from(document.body.querySelectorAll('button')).find((b) => b.textContent?.trim() === label)

describe('CatalogPanel', () => {
  beforeEach(() => {
    window.matchMedia ??= (() => ({ matches: false, addEventListener: () => {}, removeEventListener: () => {} })) as unknown as typeof window.matchMedia; vi.clearAllMocks(); roles.value = []; routeQuery.value = {} })

  it('lists catalog entries with source, commit, permissions and an Install link pinned to the commit', async () => {
    getCatalog.mockResolvedValue({ apps: [entry], fetchedAt: null, stale: false, unavailable: false, message: null })
    const wrapper = mountPanel()
    await flushPromises()
    expect(wrapper.text()).toContain('Off-site Backup')
    expect(wrapper.text()).toContain('Asks for backups:read')
    expect(wrapper.find('.link').attributes('data-to')).toContain('"commit":"0123456789abcdef0123456789abcdef01234567"')
    await wrapper.find('button[aria-label="Details of Off-site Backup"]').trigger('click')
    await flushPromises()
    expect(document.body.querySelector('a[aria-label="Source of Off-site Backup"]')!.getAttribute('href')).toBe('https://github.com/o/apps/tree/0123456789abcdef0123456789abcdef01234567/m/backup')
    expect(document.body.textContent).toContain('Commit 0123456')
    wrapper.unmount()
  })

  it('shows Open and Manage, not Install, for an app installed from the official source', async () => {
    getCatalog.mockResolvedValue({ apps: [{ ...entry, sourceId: 'official', customSource: false, installedAppId: 'app-7' }], fetchedAt: null, stale: false, unavailable: false, message: null })
    const wrapper = mountPanel()
    await flushPromises()
    const open = wrapper.find('a.catalog-open')
    expect(open.text()).toBe('Open')
    expect(open.attributes('target')).toBe('_blank')
    expect(open.attributes('href')).toContain('/apps/app-7/application')
    expect(wrapper.find('.catalog-installed').attributes('aria-label')).toBe('Manage Off-site Backup')
    expect(wrapper.find('.catalog-installed .pi-cog').exists()).toBe(true)
    expect(wrapper.find('.catalog-install').exists()).toBe(false)
    wrapper.unmount()
  })

  it('keeps the Catalog and Installed chips on a labelled row and styles main buttons with ink on paper', () => {
    expect(source).toContain(':show-label="true"')
    expect(pageFamily).toMatch(/\.p-button\.btn-main \{[^}]*background: var\(--ink\)[^}]*color: var\(--paper\)/)
    expect(pageFamily).not.toMatch(/\.p-button\.btn-main \{[^}]*on-signal/)
  })

  it('opens the running app from the main button and keeps Manage as a link to Studio', async () => {
    getCatalog.mockResolvedValue({ apps: [{ ...entry, installedAppId: 'app-1' }], fetchedAt: null, stale: false, unavailable: false, message: null })
    const wrapper = mountPanel()
    await flushPromises()
    expect(wrapper.find('a.catalog-installed').attributes('data-to')).toBe(JSON.stringify({ name: 'app-editor', params: { id: 'app-1' } }))
    await wrapper.find('button[aria-label="Details of Off-site Backup"]').trigger('click')
    await flushPromises()
    const open = document.body.querySelector('a.catalog-details__open')!
    expect(open.getAttribute('href')).toContain('/apps/app-1/application')
    expect(open.getAttribute('target')).toBe('_blank')
    expect(document.body.textContent).toContain('Manage')
    expect(document.body.querySelector('.link')!.getAttribute('data-to')).toContain('app-1')
    wrapper.unmount()
  })

  it('warns when the list is the saved copy', async () => {
    getCatalog.mockResolvedValue({ apps: [entry], fetchedAt: null, stale: true, unavailable: false, message: 'The catalog source could not be reached.' })
    const wrapper = mountPanel()
    await flushPromises()
    expect(wrapper.text()).toContain('could not be reached')
    expect(wrapper.text()).toContain('Off-site Backup')
  })

  it('shows the empty state with Retry when nothing was ever read, and Retry asks for a refresh', async () => {
    getCatalog.mockResolvedValue({ apps: [], fetchedAt: null, stale: false, unavailable: true, message: 'The catalog source could not be reached.' })
    const wrapper = mountPanel()
    await flushPromises()
    expect(wrapper.text()).toContain('The catalog could not be loaded')
    await wrapper.findAll('button').find((b) => b.text() === 'Retry')!.trigger('click')
    expect(getCatalog).toHaveBeenLastCalledWith(true, expect.objectContaining({ page: 1 }))
  })

  it('loads the list without a refresh, and the Refresh button asks the server to read the catalog again', async () => {
    getCatalog.mockResolvedValue({ apps: [entry], fetchedAt: null, stale: false, unavailable: false, message: null })
    const wrapper = mountPanel()
    await flushPromises()
    expect(getCatalog).toHaveBeenLastCalledWith(false, expect.objectContaining({ page: 1 }))
    await wrapper.findAll('button').find((b) => b.text() === 'Refresh')!.trigger('click')
    expect(getCatalog).toHaveBeenLastCalledWith(true, expect.objectContaining({ page: 1 }))
  })

  it('marks entries that need a newer server instead of offering Install', async () => {
    getCatalog.mockResolvedValue({ apps: [{ ...entry, requiresNewerServer: true }], fetchedAt: null, stale: false, unavailable: false, message: null })
    const wrapper = mountPanel()
    await flushPromises()
    expect(wrapper.text()).toContain('Needs Automaton Server 0.2.31')
    expect(wrapper.find('.link').exists()).toBe(false)
  })

  it('keeps the Git address form out of the list until Install from URL is opened, then pins it', async () => {
    roles.value = ['SysAdmin']
    getCatalog.mockResolvedValue({ apps: [], fetchedAt: null, stale: false, unavailable: false, message: null })
    resolveGitUrl.mockResolvedValue({ repo: 'o/r', folder: '', commit: 'a'.repeat(40), branch: 'dev' })
    const wrapper = mountPanel()
    await flushPromises()
    expect(document.body.querySelector('input[aria-label="Git address"]')).toBeNull()
    button('Install from URL')!.click()
    await flushPromises()
    const input = document.body.querySelector<HTMLInputElement>('input[aria-label="Git address"]')!
    input.value = 'https://github.com/o/r'
    input.dispatchEvent(new Event('input'))
    await flushPromises()
    document.body.querySelector('form')!.dispatchEvent(new Event('submit'))
    await flushPromises()
    expect(resolveGitUrl).toHaveBeenCalledWith('https://github.com/o/r')
    expect(push).toHaveBeenCalledWith({ name: 'app-install-source', query: { repo: 'o/r', folder: undefined, commit: 'a'.repeat(40), branch: 'dev' } })
    wrapper.unmount()
  })

  async function submitAddress(url: string) {
    roles.value = ['SysAdmin']
    getCatalog.mockResolvedValue({ apps: [], fetchedAt: null, stale: false, unavailable: false, message: null })
    const wrapper = mountPanel()
    await flushPromises()
    button('Install from URL')!.click()
    await flushPromises()
    const input = document.body.querySelector<HTMLInputElement>('input[aria-label="Git address"]')!
    input.value = url
    input.dispatchEvent(new Event('input'))
    await flushPromises()
    document.body.querySelector('form')!.dispatchEvent(new Event('submit'))
    await flushPromises()
    return wrapper
  }

  const gitFailure = (status: number) => Object.assign(new Error('failed'), { isAxiosError: true, response: { status, data: { message: `answer ${status}` } } })

  it('does not try the saved token when GitHub gave no answer', async () => {
    resolveGitUrl.mockReset()
    push.mockClear()
    resolveGitUrl.mockRejectedValue(gitFailure(400))
    listSecrets.mockResolvedValue([{ name: 'GIT_ACCESS_TOKEN' }])
    const wrapper = await submitAddress('https://github.com/o/pub')
    expect(resolveGitUrl).toHaveBeenCalledTimes(1)
    expect(push).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('reads a private repository with the saved token, only after GitHub did not find it without one', async () => {
    resolveGitUrl.mockReset()
    push.mockClear()
    resolveGitUrl.mockRejectedValueOnce(gitFailure(404)).mockResolvedValueOnce({ repo: 'o/priv', folder: '', commit: 'a'.repeat(40) })
    listSecrets.mockResolvedValue([{ name: 'GIT_ACCESS_TOKEN' }])
    const wrapper = await submitAddress('https://github.com/o/priv')
    expect(resolveGitUrl.mock.calls).toEqual([['https://github.com/o/priv'], ['https://github.com/o/priv', 'GIT_ACCESS_TOKEN']])
    expect(push).toHaveBeenCalledWith({ name: 'app-install-source', query: { repo: 'o/priv', folder: undefined, commit: 'a'.repeat(40), branch: undefined, private: '1' } })
    wrapper.unmount()
  })

  it('shows the first error when no token is saved', async () => {
    resolveGitUrl.mockReset()
    push.mockClear()
    resolveGitUrl.mockRejectedValue(gitFailure(404))
    listSecrets.mockResolvedValue([{ name: 'OTHER' }])
    const wrapper = await submitAddress('https://github.com/o/priv')
    expect(resolveGitUrl).toHaveBeenCalledTimes(1)
    expect(document.body.textContent).toContain('answer 404')
    expect(push).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('styles panels and links with the Studio theme tokens, not undefined legacy ones', () => {
    expect(source).toContain('var(--line)')
    expect(source).toContain('var(--p-primary-color)')
    expect(source).not.toMatch(/var\(--surface-/)
  })

  it('labels entries from a custom source with its name', async () => {
    getCatalog.mockResolvedValue({ apps: [{ ...entry, customSource: true, sourceName: 'Acme store' }], fetchedAt: null, stale: false, unavailable: false, message: null })
    const wrapper = mountPanel()
    await flushPromises()
    expect(wrapper.text()).toContain('Acme store')
  })

  it('offers Add a catalog only to a system administrator and opens the sources panel from it', async () => {
    getCatalog.mockResolvedValue({ apps: [entry], fetchedAt: null, stale: false, unavailable: false, message: null })
    const plain = mountPanel()
    await flushPromises()
    expect(button('Add a catalog')).toBeUndefined()
    expect(button('Install from URL')).toBeUndefined()
    plain.unmount()
    roles.value = ['SysAdmin']
    const admin = mountPanel()
    await flushPromises()
    expect(document.body.querySelector('.sources-stub')).toBeNull()
    button('Add a catalog')!.click()
    await flushPromises()
    expect(document.body.querySelector('.sources-stub')).not.toBeNull()
    admin.unmount()
  })

  it('marks private sources with a lock for an administrator', async () => {
    roles.value = ['SysAdmin']
    getCatalogSources.mockResolvedValue([{ id: 'acme', name: 'Acme', repo: 'a/b', branch: 'main', official: false, enabled: true, hasToken: true }])
    getCatalog.mockResolvedValue(big())
    const wrapper = mountPanel()
    await flushPromises()
    const buttons = wrapper.findAll('[aria-label="Catalog"] button')
    expect(buttons.find((b) => b.text().includes('Acme'))!.find('.pi-lock').exists()).toBe(true)
    expect(buttons.find((b) => b.text().includes('Official'))!.find('.pi-lock').exists()).toBe(false)
    wrapper.unmount()
  })

  it('does not read the admin sources for a plain user and hides the Source link of a custom source', async () => {
    getCatalog.mockResolvedValue({ apps: [{ ...entry, customSource: true, sourceName: 'Acme store' }], fetchedAt: null, stale: false, unavailable: false, message: null })
    const wrapper = mountPanel()
    await flushPromises()
    expect(getCatalogSources).not.toHaveBeenCalled()
    expect(wrapper.find('a[aria-label="Source of Off-site Backup"]').exists()).toBe(false)
    wrapper.unmount()
  })

  const many = (count: number) => Array.from({ length: count }, (_, i) => ({ ...entry, id: `a${i}`, name: `App ${i}`, folder: `m/a${i}` }))
  const facets = { categories: [{ value: 'Maintenance', label: 'Maintenance', count: 10 }, { value: 'Tools', label: 'Tools', count: 20 }], sources: [{ value: 'official', label: 'Official', count: 20 }, { value: 'acme', label: 'Acme', count: 10 }] }
  const big = (extra: object = {}) => ({ apps: many(24), fetchedAt: null, stale: false, unavailable: false, message: null, total: 30, totalApps: 30, page: 1, pageSize: 24, ...facets, ...extra })

  it('drops the Automaton prefix from official names and shows no access line when an app asks for none', async () => {
    getCatalog.mockResolvedValue({ apps: [{ ...entry, name: 'Automaton Flow Check', permissions: [] }], fetchedAt: null, stale: false, unavailable: false, message: null })
    const wrapper = mountPanel()
    await flushPromises()
    expect(wrapper.find('.app-row__name').text()).toBe('Flow Check')
    expect(wrapper.text()).not.toContain('Asks for')
  })

  it('shows the search and chips for a small catalog too but no pager', async () => {
    getCatalog.mockResolvedValue({ ...big({ apps: many(3), total: 3, totalApps: 3 }) })
    const wrapper = mountPanel()
    await flushPromises()
    expect(wrapper.find('input[aria-label="Search apps"]').exists()).toBe(true)
    expect(wrapper.find('.p-paginator').exists()).toBe(false)
  })

  it('shows search, category chips, source, Installed toggle and a pager once the catalog is bigger than 12', async () => {
    getCatalog.mockResolvedValue(big())
    const wrapper = mountPanel()
    await flushPromises()
    expect(wrapper.find('input[aria-label="Search apps"]').exists()).toBe(true)
    expect(wrapper.text()).toContain('Maintenance · 10')
    const chip = (label: string) => wrapper.findAll('button.apps-pill').find((b) => b.text() === label)!
    await chip('Installed').trigger('click')
    expect(replace).toHaveBeenLastCalledWith({ query: { installed: '1' } })
    await chip('All catalogs').trigger('click')
    expect(replace).toHaveBeenLastCalledWith({ query: {} })
    expect(wrapper.text()).toContain('Installed')
    expect(wrapper.find('[aria-label="Catalog"]').text()).toContain('Acme · 10')
    expect(wrapper.find('.p-paginator').exists()).toBe(true)
  })

  it('asks the server for the filters in the address and keeps them in the query string', async () => {
    routeQuery.value = { q: 'back', category: 'Tools', source: 'official', installed: '1', page: '2' }
    getCatalog.mockResolvedValue(big({ page: 2 }))
    const wrapper = mountPanel()
    await flushPromises()
    expect(getCatalog).toHaveBeenCalledWith(false, { q: 'back', category: 'Tools', source: 'official', installed: true, page: 2, pageSize: 24 })
    expect((wrapper.find('input[aria-label="Search apps"]').element as HTMLInputElement).value).toBe('back')
    await wrapper.findAll('button').find((b) => b.text() === 'Maintenance · 10')!.trigger('click')
    expect(replace).toHaveBeenCalledWith({ query: { q: 'back', category: 'Maintenance', source: 'official', installed: '1' } })
  })

  it('waits for a pause in typing before searching', async () => {
    vi.useFakeTimers()
    getCatalog.mockResolvedValue(big())
    const wrapper = mountPanel()
    await flushPromises()
    await wrapper.find('input[aria-label="Search apps"]').setValue('back')
    expect(replace).not.toHaveBeenCalled()
    vi.advanceTimersByTime(350)
    expect(replace).toHaveBeenCalledWith({ query: { q: 'back' } })
    vi.useRealTimers()
  })

  it('says nothing matches and clears the filters', async () => {
    routeQuery.value = { q: 'zzz' }
    getCatalog.mockResolvedValue(big({ apps: [], total: 0 }))
    const wrapper = mountPanel()
    await flushPromises()
    expect(wrapper.text()).toContain('No apps match')
    await wrapper.findAll('button').find((b) => b.text() === 'Clear filters')!.trigger('click')
    expect(replace).toHaveBeenCalledWith({ query: {} })
  })

  it('shows an Update button without a duplicate Update available pill on an installed app whose catalog version is newer', async () => {
    getCatalog.mockResolvedValue({ apps: [{ ...entry, installedAppId: 'app-7' }], fetchedAt: null, stale: false, unavailable: false, message: null })
    getCatalogUpdate.mockResolvedValue({ available: true, installedCommit: 'aaaaaaa1', latestCommit: 'bbbbbbb2', edited: false })
    applyCatalogUpdate.mockResolvedValue({})
    const wrapper = mountPanel()
    await flushPromises()
    expect(getCatalogUpdate).toHaveBeenCalledWith('app-7')
    expect(wrapper.find('[data-testid="catalog-update"]').exists()).toBe(false)
    await wrapper.get('button[aria-label="Update Off-site Backup"]').trigger('click')
    await flushPromises()
    expect(applyCatalogUpdate).toHaveBeenCalledWith('app-7', false, 'bbbbbbb2')
    expect(wrapper.find('button[aria-label="Update Off-site Backup"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('offers Retry with one short failure line for a failed catalog app on its installed commit', async () => {
    getCatalog.mockResolvedValue({ apps: [{ ...entry, installedAppId: 'app-7' }], fetchedAt: null, stale: false, unavailable: false, message: null })
    getCatalogUpdate.mockResolvedValue({ available: true, installedCommit: 'aaaaaaa1', latestCommit: 'aaaaaaa1', edited: false, deployFailed: true, deployError: 'Build failed:\n  File "x.py", line 1\nValueError: bad pin' })
    const wrapper = mountPanel()
    await flushPromises()
    const note = wrapper.get('[data-testid="catalog-update"]').text()
    expect(note).toContain('Last deploy failed')
    expect(note).toContain('Build failed: ValueError: bad pin')
    expect(note).not.toContain('File "x.py"')
    expect(wrapper.find('button[aria-label="Retry Off-site Backup"]').exists()).toBe(true)
    wrapper.unmount()
  })

  it('shows no update row when the app is current or the check fails', async () => {
    getCatalog.mockResolvedValue({ apps: [{ ...entry, installedAppId: 'app-7' }], fetchedAt: null, stale: false, unavailable: false, message: null })
    getCatalogUpdate.mockRejectedValue(new Error('403'))
    const wrapper = mountPanel()
    await flushPromises()
    expect(wrapper.find('[data-testid="catalog-update"]').exists()).toBe(false)
    expect(wrapper.find('a.catalog-open').exists()).toBe(true)
    wrapper.unmount()
  })
})
