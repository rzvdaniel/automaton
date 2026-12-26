// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { createPinia, setActivePinia } from 'pinia'
import router from './index'
import { useAuthStore } from '@/features/auth/stores/auth.store'
import { installService } from '@/features/install/services/install.service'

vi.mock('@/features/install/services/install.service', () => ({
  installService: { isBackupKeyPending: vi.fn().mockResolvedValue(false) },
}))

const guideService = vi.hoisted(() => ({ get: vi.fn() }))
vi.mock('@/features/home/services/setup-guide.service', () => ({ setupGuideService: guideService }))

function guideAnswer(hidden: boolean, states: string[]) {
  return { steps: states.map((state, i) => ({ id: `s${i}`, title: `S${i}`, detail: '', state, canSkip: true, actionLabel: '', actionPath: '' })), doneCount: 0, total: states.length, hidden, finished: false }
}

describe('studio router', () => {
  it('makes Home the start page', () => {
    const resolved = router.resolve('/')
    expect(resolved.matched.some((record) => record.redirect)).toBe(true)
    expect(router.resolve({ name: 'home' }).path).toBe('/home')
    expect(router.resolve({ name: 'apps' }).path).toBe('/apps')
  })

  it('never navigates to a route name that does not exist', () => {
    const sources = import.meta.glob('../**/*.{vue,ts}', { query: '?raw', import: 'default', eager: true }) as Record<string, string>
    const known = new Set(router.getRoutes().map((route) => route.name).filter(Boolean))
    const missing: string[] = []
    for (const [file, text] of Object.entries(sources)) {
      if (file.endsWith('.test.ts')) continue
      for (const match of text.matchAll(/(?:router|\$router)\.(?:push|replace)\(\{\s*name:\s*'([^']+)'/g)) {
        if (!known.has(match[1])) missing.push(`${file}: ${match[1]}`)
      }
    }
    expect(missing).toEqual([])
  })

  it.each([
    '/flows',
    '/flows/generate',
    '/steps',
    '/steps/new',
    '/steps/abc',
    '/ai-keys',
    '/ai-keys/add',
    '/ai-keys/abc/edit',
    '/billing',
    '/billing/success',
    '/billing/cancel',
    '/pricing',
    '/projects',
    '/projects/abc/settings',
    '/my-apps',
    '/my-apps/abc',
    '/organizations/abc/projects',
    '/admin/dashboard',
    '/admin/ai-providers',
    '/admin/ai-providers/abc/models',
    '/admin/ai-settings',
    '/admin/ai-guidance',
    '/admin/subscription-plans',
    '/admin/marketplace-apps',
  ])('shows the not-found page for removed route %s', (path) => {
    expect(router.resolve(path).name).toBe('not-found')
  })

  it.each([
    ['/apps', 'apps'],
    ['/apps/catalog', 'apps-catalog'],
    ['/runners', 'runners'],
    ['/server', 'server'],
    ['/settings', 'settings'],
    ['/people', 'people'],
    ['/organizations', 'organizations'],
    ['/organizations/abc/members', 'organization-members'],
    ['/admin/users', 'admin-users'],
  ])('keeps %s', (path, name) => {
    expect(router.resolve(path).name).toBe(name)
  })

  it.each([
    ['/catalog', 'apps-catalog'],
    ['/backups', 'admin-backups'],
  ])('sends the menu name %s to its page', (path, name) => {
    const matched = router.resolve(path).matched
    expect(matched[matched.length - 1]?.redirect).toEqual({ name })
  })

  it.each(['organizations', 'admin-users'])('sends the %s list to the People page', (name) => {
    expect(router.getRoutes().find((route) => route.name === name)?.redirect).toEqual({ name: 'people' })
  })

  it('sends the old admin app page to the app page Admin tab', () => {
    const matched = router.resolve('/admin/apps/a1').matched
    const redirect = matched[matched.length - 1]?.redirect as (to: { params: Record<string, string> }) => unknown
    expect(redirect({ params: { appId: 'a1' } })).toEqual({ path: '/apps/a1', query: { view: 'admin' } })
  })

  it.each(['apikeys', 'downloads', 'admin-installation'])('sends the old %s page to Settings', (name) => {
    const redirect = router.getRoutes().find((route) => route.name === name)?.redirect as { path: string; hash: string }
    expect(redirect.path).toBe('/settings')
    expect(['#keys', '#connect', '#email']).toContain(redirect.hash)
  })

  describe('CLI approval page', () => {
    const approval = '/cli/authorize?code=abc&state=x%20y'

    beforeEach(async () => {
      setActivePinia(createPinia())
      await router.replace('/login')
    })

    it('keeps a signed-in user on the page with its query', async () => {
      const auth = useAuthStore()
      auth.accessToken = 'token'
      auth.user = { id: 'u1', email: 'a@b.c', name: 'A' } as typeof auth.user
      auth.isInitialized = true
      await router.push(approval)
      expect(router.currentRoute.value.name).toBe('cli-authorize')
      expect(router.currentRoute.value.fullPath).toBe(approval)
    })

    it('sends a signed-out user to login and back to the page', async () => {
      const auth = useAuthStore()
      auth.isInitialized = true
      await router.push(approval)
      const current = router.currentRoute.value
      expect(current.path).toBe('/login')
      expect(current.query.redirect).toBe(approval)
    })
  })

  describe('Claude connector consent page', () => {
    const consent = '/mcp/authorize?client_id=abc&state=x%20y'

    beforeEach(async () => {
      setActivePinia(createPinia())
      await router.replace('/login')
    })

    it('keeps a signed-in user on the page with its query', async () => {
      const auth = useAuthStore()
      auth.accessToken = 'token'
      auth.user = { id: 'u1', email: 'a@b.c', name: 'A' } as typeof auth.user
      auth.isInitialized = true
      await router.push(consent)
      expect(router.currentRoute.value.name).toBe('mcp-authorize')
      expect(router.currentRoute.value.fullPath).toBe(consent)
    })

    it('sends a signed-out user to login and back to the page', async () => {
      const auth = useAuthStore()
      auth.isInitialized = true
      await router.push(consent)
      const current = router.currentRoute.value
      expect(current.path).toBe('/login')
      expect(current.query.redirect).toBe(consent)
    })

    it('still sends a signed-in user away from the login page', async () => {
      const auth = useAuthStore()
      auth.accessToken = 'token'
      auth.user = { id: 'u1', email: 'a@b.c', name: 'A' } as typeof auth.user
      auth.isInitialized = true
      await router.push('/home')
      await router.push('/login')
      expect(router.currentRoute.value.path).not.toBe('/login')
    })
  })
})

describe('admin apps redirect', () => {
  it('sends /admin/apps to Server > Apps', () => {
    const resolved = router.resolve('/admin/apps')
    expect(router.resolve({ name: 'server', params: { tab: 'apps' } }).path).toBe('/server/apps')
    expect(resolved.name).toBe('admin-apps')
  })
})

describe('the Admin menu entry', () => {
  it.each([['SysAdmin', 'admin-permission-requests'], ['Admin', 'admin-logs']])('opens an Admin page for %s', async (role, name) => {
    setActivePinia(createPinia())
    const auth = useAuthStore()
    auth.accessToken = 'token'
    auth.user = { id: 'u1', email: 'a@b.c', name: 'A', roles: [role] } as unknown as typeof auth.user
    auth.isInitialized = true
    await router.replace('/home')
    await router.push('/admin')
    expect(router.currentRoute.value.name).toBe(name)
  })
})

describe('the backup key step', () => {
  beforeEach(async () => {
    setActivePinia(createPinia())
    await router.replace('/login')
    vi.mocked(installService.isBackupKeyPending).mockReset()
  })

  function signedIn(justSignedIn: boolean) {
    const auth = useAuthStore()
    auth.accessToken = 'token'
    auth.user = { id: 'u1', email: 'a@b.c', name: 'A', roles: ['SysAdmin'] } as typeof auth.user
    auth.isInitialized = true
    auth.justSignedIn = justSignedIn
  }

  it('follows a sign-in with a pending key and remembers where the person was going', async () => {
    vi.mocked(installService.isBackupKeyPending).mockResolvedValue(true)
    signedIn(true)
    await router.push('/apps')
    expect(router.currentRoute.value.name).toBe('setup-guide')
    expect(router.currentRoute.value.params.step).toBe('backup-key')
    expect(router.currentRoute.value.query.next).toBe('/apps')
  })

  it('leaves everyone else where they were going', async () => {
    vi.mocked(installService.isBackupKeyPending).mockResolvedValue(false)
    signedIn(true)
    await router.push('/apps')
    expect(router.currentRoute.value.name).toBe('apps')
  })

  it('keeps the old backup key address working', async () => {
    vi.mocked(installService.isBackupKeyPending).mockResolvedValue(false)
    signedIn(false)
    const auth = useAuthStore()
    auth.user = { id: 'u1', email: 'a@b.c', name: 'A', roles: ['SysAdmin'] } as typeof auth.user
    await router.push('/install/backup-key')
    expect(router.currentRoute.value.name).toBe('setup-guide')
    expect(router.currentRoute.value.params.step).toBe('backup-key')
  })
})

describe('the setup guide after sign-in', () => {
  beforeEach(async () => {
    setActivePinia(createPinia())
    await router.replace('/login')
    vi.mocked(installService.isBackupKeyPending).mockReset().mockResolvedValue(false)
    guideService.get.mockReset()
    const auth = useAuthStore()
    auth.accessToken = 'token'
    auth.user = { id: 'u1', email: 'a@b.c', name: 'A', roles: ['SysAdmin'] } as typeof auth.user
    auth.isInitialized = true
    auth.justSignedIn = true
  })

  it('opens by itself at the next open step on the first sign-in', async () => {
    guideService.get.mockResolvedValue(guideAnswer(false, ['done', 'open', 'open']))
    await router.push('/apps')
    expect(router.currentRoute.value.name).toBe('setup-guide')
    expect(router.currentRoute.value.params.step).toBe('s1')
  })

  it('stays away after Finish later', async () => {
    guideService.get.mockResolvedValue(guideAnswer(true, ['open', 'open']))
    await router.push('/apps')
    expect(router.currentRoute.value.name).toBe('apps')
  })

  it('stays away for someone who is not a system administrator', async () => {
    useAuthStore().user = { id: 'u2', email: 'x@b.c', name: 'X', roles: ['User'] } as never
    await router.push('/apps')
    expect(guideService.get).not.toHaveBeenCalled()
    expect(router.currentRoute.value.name).toBe('apps')
  })
})
