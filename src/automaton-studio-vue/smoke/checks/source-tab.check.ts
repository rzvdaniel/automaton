import { mkdirSync } from 'node:fs'
import { join } from 'node:path'
import { expect, test } from '@playwright/test'
import { goTo, signIn } from '../accounts'

// Example branch check (read-only): open the first app's Source tab and save a screenshot.
const dir = process.env.AUTOMATON_SMOKE_DIR || 'smoke-results'

test('Source tab of the first app', async ({ browser }) => {
  const page = await signIn(browser, 'ADMIN')
  await goTo(page, '/apps')
  const app = page.locator('a[href^="/apps/"]:not([href*="catalog"]):not([href*="install"])').first()
  await app.waitFor({ timeout: 15_000 }).catch(() => {})
  test.skip((await app.count()) === 0, 'the server has no apps')
  const id = /^\/apps\/([^/?#]+)/.exec((await app.getAttribute('href')) ?? '')![1]
  await goTo(page, `/apps/${id}?view=source`)
  await expect(page.getByRole('tab', { name: 'Source' })).toBeVisible()
  mkdirSync(dir, { recursive: true })
  await page.screenshot({ path: join(dir, 'source-tab.png'), fullPage: true })
})
