import { mkdirSync } from 'node:fs'
import { join } from 'node:path'
import { expect, test } from '@playwright/test'
import { goTo, signIn } from '../accounts'

const dir = process.env.AUTOMATON_SMOKE_DIR || 'smoke-results'

test('Install page Secrets tab shows secrets with an empty filter and no password input', async ({ browser }) => {
  const page = await signIn(browser, 'ADMIN')
  await goTo(page, '/apps/catalog')
  const card = page.getByText(/vaultwarden/i).first()
  await card.waitFor({ timeout: 20_000 })
  await card.click()
  await page.getByRole('link', { name: /^install/i }).or(page.getByRole('button', { name: /^install/i })).first().click()
  await page.waitForURL(/\/apps\/install\//, { timeout: 20_000 })
  mkdirSync(dir, { recursive: true })
  await page.getByRole('tab', { name: /settings/i }).waitFor()
  await page.screenshot({ path: join(dir, 'install-settings.png'), fullPage: true })

  await page.getByRole('tab', { name: /secrets/i }).click()
  const filter = page.getByTestId('install-filter')
  await expect(filter).toHaveValue('')
  await expect(page.locator('input[type="password"]')).toHaveCount(0)
  const box = page.locator('input[id^="secrets-"]').first()
  await expect(box).toBeVisible()
  expect(await box.evaluate((el) => getComputedStyle(el).getPropertyValue('-webkit-text-security'))).toBe('disc')
  await page.screenshot({ path: join(dir, 'install-secrets.png'), fullPage: true })
})
