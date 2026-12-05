import { mkdirSync } from 'node:fs'
import { join } from 'node:path'
import { expect, test } from '@playwright/test'
import { goTo, signIn } from '../accounts'

const dir = process.env.AUTOMATON_SMOKE_DIR || 'smoke-results'

test('Continue stays disabled until the backup key is saved', async ({ browser }) => {
  const page = await signIn(browser, 'ADMIN')
  await goTo(page, '/install/backup-key')
  const next = page.getByRole('button', { name: 'Continue' })
  await expect(page.locator('[data-test=backup-key-warning]')).toBeVisible()
  await expect(next).toBeDisabled()
  await page.getByText('I saved it in my password manager').click()
  await expect(next).toBeEnabled()
  mkdirSync(dir, { recursive: true })
  await page.screenshot({ path: join(dir, 'backup-key.png'), fullPage: true })
})
