import { mkdirSync } from 'node:fs'
import { join } from 'node:path'
import { expect, test } from '@playwright/test'
import { goTo, signIn } from '../accounts'

const dir = process.env.AUTOMATON_SMOKE_DIR || 'smoke-results'

test('Install page filter bar and value boxes match the rest of Studio', async ({ browser }) => {
  const page = await signIn(browser, 'ADMIN')
  await goTo(page, '/apps/catalog')
  const link = page.getByRole('link', { name: 'Install Backup Warden' })
  await link.waitFor({ timeout: 20_000 })
  await link.click()
  await page.waitForURL(/\/apps\/install/, { timeout: 20_000 })
  mkdirSync(dir, { recursive: true })

  for (const tab of ['Settings', 'Secrets']) {
    await page.getByRole('tab', { name: new RegExp(tab) }).click()
    await expect(page.locator('.apps-search .pi-search')).toBeVisible()
    await expect(page.getByRole('button', { name: /^All \d+/ })).toBeVisible()
    await expect(page.getByTestId('install-filter')).toHaveValue('')
    const box = page.locator('input.value-box').first()
    await expect(box).toBeVisible()
    const { fontSize, height } = await box.evaluate((el) => ({ fontSize: getComputedStyle(el).fontSize, height: el.getBoundingClientRect().height }))
    expect(fontSize).toBe('13px')
    expect(height).toBeLessThanOrEqual(36)
    expect(height).toBeGreaterThanOrEqual(30)
    const nameHeight = await page.locator('#install-name').evaluate((el) => el.getBoundingClientRect().height)
    expect(nameHeight).toBeGreaterThan(height)
    await page.screenshot({ path: join(dir, `install-${tab.toLowerCase()}.png`), fullPage: true })
  }
})
