import { mkdirSync } from 'node:fs'
import { join } from 'node:path'
import { expect, test } from '@playwright/test'
import { goTo, signIn } from '../accounts'

const dir = process.env.AUTOMATON_SMOKE_DIR || 'smoke-results'

test('Continue stays disabled until the pasted key is the backup key', async ({ browser }) => {
  const page = await signIn(browser, 'ADMIN')
  await goTo(page, '/install/backup-key')
  const next = page.locator('[data-test=check-key]')
  await expect(page.locator('[data-test=backup-key-warning]')).toBeVisible()
  await expect(next).toBeDisabled()
  await page.locator('[data-test=pasted-key]').fill('AGE-SECRET-KEY-1NOTTHEKEY')
  await expect(next).toBeEnabled()
  await next.click()
  await expect(page.locator('[data-test=key-state]')).toContainText('This is not the backup key')
  mkdirSync(dir, { recursive: true })
  await page.screenshot({ path: join(dir, 'backup-key.png'), fullPage: true })
})
