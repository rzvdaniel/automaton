import { mkdirSync } from 'node:fs'
import { join } from 'node:path'
import { expect, test, type Page } from '@playwright/test'
import { goTo, signIn } from '../accounts'

const dir = process.env.AUTOMATON_SMOKE_DIR || 'smoke-results'
const popup = (page: Page) => page.getByTestId('info-popup')

async function measure(page: Page) {
  return page.evaluate(() => ({
    page: document.documentElement.scrollWidth - document.documentElement.clientWidth,
    list: [...document.querySelectorAll('.list')].map((el) => el.scrollWidth - el.clientWidth),
    listWidth: document.querySelector('.list')!.clientWidth,
    rows: [...document.querySelectorAll('.srow')].map((row) => {
      const input = row.querySelector('input')!.getBoundingClientRect()
      const after = row.querySelector('.after')!.getBoundingClientRect()
      return { input: Math.round(input.width), free: Math.round(row.getBoundingClientRect().width - after.width - parseFloat(getComputedStyle(row).columnGap)) }
    }),
  }))
}

test('Install page value boxes and help popup at 1920, 1140 and 360px', async ({ browser }) => {
  const page = await signIn(browser, 'ADMIN')
  await goTo(page, '/apps/catalog')
  const link = page.getByRole('link', { name: /^Install (Vaultwarden|Backup Warden)$/ })
  await link.first().waitFor({ timeout: 20_000 })
  const vault = page.getByRole('link', { name: 'Install Vaultwarden' })
  await ((await vault.count()) ? vault : link).first().click()
  await page.waitForURL(/\/apps\/install/, { timeout: 20_000 })
  mkdirSync(dir, { recursive: true })

  for (const width of [1920, 1140, 360]) {
    await page.setViewportSize({ width, height: width === 360 ? 780 : 1000 })
    for (const tab of ['Settings', 'Secrets']) {
      await page.getByRole('tab', { name: new RegExp(tab) }).click()
      await expect(page.locator('.srow').first()).toBeVisible()
      const sizes = await measure(page)
      console.log(width, tab, JSON.stringify(sizes))
      expect(sizes.page).toBeLessThanOrEqual(0)
      for (const overflow of sizes.list) expect(overflow).toBeLessThanOrEqual(0)
      for (const row of sizes.rows) {
        expect(row.input).toBeLessThanOrEqual(420)
        if (width === 360) expect(row.input).toBeGreaterThanOrEqual(Math.min(row.free, 420) - 1)
        else expect(row.input).toBeGreaterThanOrEqual(220)
      }
      const buttons = page.locator('.list [data-testid="info-button"]')
      if (!(await buttons.count())) continue
      await buttons.first().click()
      await expect(popup(page)).toHaveCount(1)
      if ((await buttons.count()) > 1) {
        await buttons.nth(1).click({ force: true })
        await expect(popup(page)).toHaveCount(1)
        await expect(buttons.nth(1)).toHaveAttribute('aria-expanded', 'true')
        await expect(buttons.first()).toHaveAttribute('aria-expanded', 'false')
        await page.keyboard.press('Escape')
        await expect(popup(page)).toHaveCount(0)
        await buttons.first().click()
      }
      await expect(popup(page)).toBeVisible()
      await page.waitForTimeout(400)
      const box = (await popup(page).boundingBox())!
      expect(box.x).toBeGreaterThanOrEqual(0)
      expect(box.x + box.width).toBeLessThanOrEqual(width)
      await page.screenshot({ path: join(dir, `help-${width}-${tab.toLowerCase()}.png`), fullPage: width === 360 })
      await buttons.first().click()
      await expect(popup(page)).toHaveCount(0)
    }
  }

  await page.setViewportSize({ width: 1140, height: 1000 })
  await goTo(page, '/apps/catalog')
  await page.getByRole('button', { name: /add a catalog/i }).click()
  const buttons = page.locator('.catalog-sources [data-testid="info-button"], .p-drawer [data-testid="info-button"]')
  await buttons.first().click()
  await buttons.nth(1).click({ force: true })
  await expect(popup(page)).toHaveCount(1)
  await page.waitForTimeout(400)
  await page.screenshot({ path: join(dir, 'help-catalog-sources.png') })
  await page.keyboard.press('Escape')
  await expect(popup(page)).toHaveCount(0)
  await expect(buttons.first()).toBeVisible()
})
