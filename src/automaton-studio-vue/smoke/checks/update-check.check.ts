import { mkdirSync } from 'node:fs'
import { join } from 'node:path'
import { expect, test } from '@playwright/test'
import { goTo, signIn } from '../accounts'

// Read-only: the page of an installed app while its update check runs, after it failed, and after Try again (#2856).
const dir = process.env.AUTOMATON_SMOKE_DIR || 'smoke-results'

test('the check for updates of an installed app', async ({ browser }) => {
  const page = await signIn(browser, 'ADMIN')
  mkdirSync(dir, { recursive: true })
  let id = ''
  await page.route('**/api/catalog/apps/*/update*', async (route) => {
    const url = new URL(route.request().url())
    if (url.searchParams.get('refresh')) return route.fulfill({ json: { available: false, installedCommit: 'a', latestCommit: null, newSecrets: [], newSettings: [], newPermissions: [], checked: true } })
    await new Promise((resolve) => setTimeout(resolve, 4000))
    return route.fulfill({ status: 502, body: '' })
  })
  await goTo(page, '/apps')
  const links = page.locator('a[href^="/apps/"]:not([href*="catalog"]):not([href*="install"])')
  await links.first().waitFor({ timeout: 15_000 }).catch(() => {})
  const hrefs = await links.evaluateAll((items) => items.map((item) => item.getAttribute('href') ?? ''))
  for (const href of new Set(hrefs)) {
    id = /^\/apps\/([^/?#]+)/.exec(href)?.[1] ?? ''
    await goTo(page, `/apps/${id}`)
    if (await page.getByTestId('installed-from').waitFor({ timeout: 5000 }).then(() => true, () => false)) break
    id = ''
  }
  test.skip(!id, 'the server has no installed app')

  await goTo(page, `/apps/${id}`)
  await expect(page.getByTestId('app-health')).toHaveText('checking for updates…')
  await page.screenshot({ path: join(dir, 'update-checking.png') })
  await expect(page.getByTestId('update-check')).toContainText('Could not check for updates')
  await expect(page.getByTestId('app-health')).not.toHaveText('checking for updates…')
  await page.screenshot({ path: join(dir, 'update-failed.png') })
  await page.getByTestId('update-check-retry').click()
  await expect(page.getByTestId('update-check')).toHaveText('Up to date')
  await page.screenshot({ path: join(dir, 'update-none.png') })

  await page.unroute('**/api/catalog/apps/*/update*')
  await page.route('**/api/catalog/apps/*/update*', (route) =>
    route.fulfill({ json: { available: false, installedCommit: 'a', latestCommit: null, newSecrets: [], newSettings: [], newPermissions: [], checked: null } }))
  await goTo(page, '/apps')
  await goTo(page, `/apps/${id}`)
  await expect(page.getByTestId('update-check')).toHaveText('Follows no branch, so there are no updates to check')
  await page.screenshot({ path: join(dir, 'update-no-branch.png') })
})
