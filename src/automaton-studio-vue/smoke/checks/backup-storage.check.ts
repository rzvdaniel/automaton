import { mkdirSync } from 'node:fs'
import { join } from 'node:path'
import { expect, test } from '@playwright/test'
import { goTo, signIn } from '../accounts'

const dir = process.env.AUTOMATON_SMOKE_DIR || 'smoke-results'

// Viewing only: lists the machines and opens the Storage tab without saving anything.
test('the Backups page lists the machines and has a Storage tab', async ({ browser }) => {
  const page = await signIn(browser, 'ADMIN')
  await goTo(page, '/admin/backups')
  await expect(page.locator('[data-test=machines]')).toBeVisible()
  await expect(page.locator('[data-test=tile-key]')).toBeVisible()
  await page.locator('[data-test=tab-storage]').click()
  await expect(page.locator('[data-test=schedule-card]')).toBeVisible()
  await expect(page.locator('[data-test=storage-card]')).toContainText('All machines share this one storage key')
  mkdirSync(dir, { recursive: true })
  await page.screenshot({ path: join(dir, 'backup-storage.png'), fullPage: true })
})
