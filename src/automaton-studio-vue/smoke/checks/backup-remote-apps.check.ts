import { mkdirSync } from 'node:fs'
import { join } from 'node:path'
import { expect, test } from '@playwright/test'
import { goTo, signIn } from '../accounts'

const dir = process.env.AUTOMATON_SMOKE_DIR || 'smoke-results'
const remoteAppId = process.env.REMOTE_APP_ID
const localAppId = process.env.LOCAL_APP_ID

// Without REMOTE_APP_ID this is the one-Runner case: no warning anywhere.
test('Apps on another machine are named as not backed up, apps on this server are not', async ({ browser }) => {
  const page = await signIn(browser, 'ADMIN')
  mkdirSync(dir, { recursive: true })
  const mode = remoteAppId ? 'remote' : 'one-runner'

  await goTo(page, '/backups')
  await expect(page.getByTestId('tab-overview').or(page.locator('[data-test=tab-overview]'))).toBeVisible({ timeout: 20_000 })
  const card = page.locator('[data-test=problem-remote]')
  if (remoteAppId) {
    await expect(card).toContainText('Not backed up: runs on another machine')
    await expect(card.locator('[data-test=remote-app]')).toHaveCount(1)
    await expect(card).toContainText(process.env.REMOTE_APP_NAME!)
  } else {
    await expect(card).toHaveCount(0)
    await expect(page.getByText('another machine')).toHaveCount(0)
  }
  await page.locator('.studio-page').first().screenshot({ path: join(dir, `${mode}-backups-page.png`) })

  for (const [kind, id] of [['remote', remoteAppId], ['local', localAppId]] as const) {
    if (!id) continue
    await goTo(page, '/backups') // the app page only reloads when it is entered afresh
    await goTo(page, `/apps/${id}?view=backups`)
    const tab = page.getByTestId('app-backups')
    await expect(tab.getByText('All server backups')).toBeVisible({ timeout: 20_000 })
    if (remoteAppId) await expect(page.getByRole('heading', { level: 1, name: process.env.REMOTE_APP_NAME })).toHaveCount(kind === 'remote' ? 1 : 0)
    if (kind === 'remote') await expect(tab.getByTestId('remote-app')).toContainText('this app runs on another machine')
    else await expect(tab.getByTestId('remote-app')).toHaveCount(0)
    await tab.screenshot({ path: join(dir, `${mode}-${kind}-app.png`) })
  }
})
