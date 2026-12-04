import { mkdirSync } from 'node:fs'
import { join } from 'node:path'
import { expect, test, type Page } from '@playwright/test'
import { goTo, hasCredentials, signIn } from './accounts'

// Read-only checks of the main Studio pages after an install or update. Each page is also saved as a screenshot in
// smoke-results/ (or AUTOMATON_SMOKE_DIR) so a reviewer can look at it. Checks run in order on one signed-in page per role.
test.describe.configure({ mode: 'serial' })

const smokeDir = process.env.AUTOMATON_SMOKE_DIR || 'smoke-results'
const heading = (page: Page, name: string | RegExp) => page.getByRole('heading', { name, exact: typeof name === 'string' })

/** Optional branches (no app or project on the server) are reported, not passed silently. */
function skipped(what: string) {
  test.info().annotations.push({ type: 'skipped', description: what })
}

async function shot(page: Page, name: string) {
  mkdirSync(smokeDir, { recursive: true })
  await page.screenshot({ path: join(smokeDir, `${name}.png`), fullPage: true })
}

function isExpectedFailure(status: number, url: string): boolean {
  if (status === 401) return true
  // AppDocsTab probes optional README files in app source; a static hello app has none.
  if (status === 404 && /\/api\/apps\/[^/]+\/source\/(docs\/)?README\.md$/i.test(url)) return true
  return false
}

interface PageGuard {
  reset(): void
  assertClean(context: string): void
}

// The upgrade and fresh-install checks also run this smoke against the previous release, whose index.html still links
// Google Fonts (#1924). Tolerate that one CSP error only while the served page links the font host; a build that
// serves its own fonts is checked strictly.
async function servedPageLinksGoogleFonts(page: Page): Promise<boolean> {
  const res = await page.request.get('/')
  return res.ok() && /fonts\.googleapis\.com/.test(await res.text())
}

function isGoogleFontsCspError(text: string): boolean {
  return /Content Security Policy/.test(text) && /https:\/\/fonts\.googleapis\.com\//.test(text)
}

function attachPageGuard(page: Page, tolerateGoogleFonts = false): PageGuard {
  let consoleErrors: string[] = []
  let failedRequests: string[] = []
  let expected404Count = 0

  page.on('console', (msg) => {
    if (msg.type() === 'error') {
      const text = msg.text()
      if (expected404Count > 0 && text.includes('status of 404')) return
      if (tolerateGoogleFonts && isGoogleFontsCspError(text)) return
      consoleErrors.push(text)
    }
  })

  page.on('pageerror', (err) => {
    consoleErrors.push(`pageerror: ${err.message}`)
  })

  page.on('response', (res) => {
    const status = res.status()
    const url = res.url()
    if (status >= 400) {
      if (isExpectedFailure(status, url)) {
        if (status === 404) expected404Count += 1
        return
      }
      failedRequests.push(`${status} ${res.request().method()} ${url}`)
    }
  })

  return {
    reset() {
      consoleErrors = []
      failedRequests = []
      expected404Count = 0
    },
    assertClean(context: string) {
      const reasons: string[] = []
      for (const req of failedRequests) reasons.push(`failed request: ${req}`)
      for (const err of consoleErrors) reasons.push(`console error: ${err}`)
      expect(reasons, `${context} had errors:\n${reasons.join('\n')}`).toEqual([])
    },
  }
}

async function openPage(page: Page, path: string) {
  const res = await page.request.get(path)
  expect(res.status(), `GET ${path} should return HTTP 200`).toBe(200)
  await goTo(page, path)
}

test.describe('as the system administrator', () => {
  let page: Page
  let guard: PageGuard
  let resolvedAppId = process.env.AUTOMATON_TEST_APP_ID ?? ''
  const appNamePattern = process.env.AUTOMATON_TEST_APP_NAME
    ? new RegExp(process.env.AUTOMATON_TEST_APP_NAME.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'))
    : null

  test.beforeAll(async ({ browser }) => {
    page = await signIn(browser, 'ADMIN')
    guard = attachPageGuard(page, await servedPageLinksGoogleFonts(page))
    if (process.env.STUDIO_SMOKE_BREAK_APPS === '1') {
      await page.route('**/api/apps*', (route) =>
        route.fulfill({
          status: 500,
          contentType: 'application/json',
          body: '{"error":"Injected 500 for smoke failure test"}',
        }),
      )
    }
  })
  test.beforeEach(() => {
    guard.reset()
  })
  test.afterEach(async () => {
    await page.waitForLoadState('networkidle', { timeout: 5_000 }).catch(() => {})
    guard.assertClean(test.info().title)
  })
  test.afterAll(async () => {
    await page?.context().close()
  })

  test('Home page loads', async () => {
    await openPage(page, '/home')
    await expect(heading(page, 'Home')).toBeVisible()
    await shot(page, 'admin-home')
  })

  test('Apps start page loads', async () => {
    await openPage(page, '/apps')
    await expect(heading(page, 'Apps')).toBeVisible()
    if (!resolvedAppId) {
      const href = await page.locator('a[href^="/apps/"]').first().getAttribute('href').catch(() => null)
      const match = href ? /^\/apps\/([^/?#]+)/.exec(href) : null
      if (match) resolvedAppId = match[1]
    }
    await shot(page, 'admin-apps-start')
  })

  test('Server page loads', async () => {
    await openPage(page, '/server')
    await expect(heading(page, 'Server')).toBeVisible()
    await shot(page, 'admin-server')
  })

  test('Admin → Users opens People, lists members and opens Create with password', async () => {
    await openPage(page, '/admin/users')
    await expect(page).toHaveURL(/\/people/)
    await expect(heading(page, 'People')).toBeVisible()
    await expect(page.getByRole('heading', { name: /^Members\b/ })).toBeVisible()
    // At least one member row (the signed-in administrator).
    await expect(page.locator('.studio-row').first()).toBeVisible()
    await page.getByRole('button', { name: 'Create with password' }).click()
    await expect(page.getByText('Must choose a new password at first sign-in')).toBeVisible()
    await shot(page, 'admin-add-user')
    await page.keyboard.press('Escape')
  })

  test('the old Admin → Apps address lists apps and opens one', async () => {
    await openPage(page, '/admin/apps')
    const list = page.getByTestId('server-apps')
    const previous = page.getByText('Every app on this server')
    await expect(list.or(previous)).toBeVisible()
    await shot(page, 'admin-apps')
    if (await list.isVisible()) {
      const open = list.getByRole('button', { name: /^(Open|Review)$/ }).first()
      if (await open.count()) {
        await open.click()
        await expect(page).toHaveURL(/\/apps\/|permission-requests/)
        await shot(page, 'admin-app')
      } else skipped('Opening an app: the server has no apps')
      return
    }
    const app = page.locator('a[href*="/admin/apps/"]').first()
    if (await app.count()) {
      await app.click()
      await page.getByRole('tab', { name: 'Permissions' }).click()
      await expect(page.getByText('App permissions')).toBeVisible()
      await shot(page, 'admin-app-permissions')
    } else skipped('Permissions tab: the server has no apps')
  })

  test('Admin → Installation opens Settings on the Email tab', async () => {
    await openPage(page, '/admin/installation')
    await expect(page).toHaveURL(/\/settings#email/)
    await expect(heading(page, 'Settings')).toBeVisible()
    await expect(page.getByTestId('email-tab')).toBeVisible()
    await shot(page, 'admin-installation')
  })

  test('phone width has no horizontal scroll on Apps and Settings', async () => {
    const original = page.viewportSize()
    await page.setViewportSize({ width: 390, height: 844 })
    try {
      for (const path of ['/apps', '/settings']) {
        await openPage(page, path)
        const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)
        expect(overflow, path).toBeLessThanOrEqual(1)
      }
    } finally {
      if (original) await page.setViewportSize(original)
    }
  })

  test('dark theme renders', async () => {
    // Sets the theme class directly: the toolbar switch also saves the choice to the user's settings on the server.
    await openPage(page, '/admin/users')
    const background = () =>
      page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue('--p-content-background').trim())
    await page.evaluate(() => document.documentElement.classList.remove('app-dark'))
    const light = await background()
    await page.evaluate(() => document.documentElement.classList.add('app-dark'))
    await expect.poll(background).not.toBe(light)
    await shot(page, 'admin-users-dark')
    await page.evaluate(() => document.documentElement.classList.remove('app-dark'))
  })

  test('a direct load of /apikeys shows Studio, not the API (#540)', async () => {
    const res = await page.goto('/apikeys')
    expect(res?.status()).toBe(200)
    await expect(page).not.toHaveURL(/\/login/)
    await expect(page).toHaveURL(/\/settings#keys/)
    await expect(heading(page, 'Settings')).toBeVisible()
    await shot(page, 'admin-apikeys')
  })

  // App tabs run last: navigating away from /apps/:id can fire empty-id requests on older releases.
  for (const tab of [
    { view: 'overview', label: 'Overview', slug: 'admin-app-overview' },
    { view: 'settings', label: 'Settings', slug: 'admin-app-settings' },
    { view: 'actions', label: 'Actions', slug: 'admin-app-actions' },
    { view: 'docs', label: 'Docs', slug: 'admin-app-docs' },
  ]) {
    test(`App ${tab.label} tab loads`, async () => {
      if (!resolvedAppId) {
        skipped(`App ${tab.label} tab: the server has no apps`)
        return
      }
      await openPage(page, `/apps/${resolvedAppId}?view=${tab.view}`)
      const targetHeading = appNamePattern
        ? page.getByRole('heading', { name: appNamePattern }).first()
        : page.getByRole('heading').first()
      await expect(targetHeading).toBeVisible()
      await shot(page, tab.slug)
    })
  }
})

test.describe('as a regular user', () => {
  test.skip(!hasCredentials('USER'), 'No USER account configured')

  let page: Page
  let guard: PageGuard
  test.beforeAll(async ({ browser }) => {
    page = await signIn(browser, 'USER')
    guard = attachPageGuard(page, await servedPageLinksGoogleFonts(page))
  })
  test.beforeEach(() => {
    guard.reset()
  })
  test.afterEach(async () => {
    await page.waitForLoadState('networkidle', { timeout: 5_000 }).catch(() => {})
    guard.assertClean(test.info().title)
  })
  test.afterAll(async () => {
    await page?.context().close()
  })

  test('Apps start page loads and Admin is refused', async () => {
    await openPage(page, '/apps')
    await expect(heading(page, 'Apps')).toBeVisible()
    await shot(page, 'user-apps-start')
    await goTo(page, '/admin/users')
    await expect(page).not.toHaveURL(/\/admin/)
  })

  test('phone width has no horizontal scroll', async () => {
    await page.setViewportSize({ width: 390, height: 844 })
    await openPage(page, '/apps')
    await expect(heading(page, 'Apps')).toBeVisible()
    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)
    expect(overflow).toBeLessThanOrEqual(1)
    await shot(page, 'user-phone')
  })
})
