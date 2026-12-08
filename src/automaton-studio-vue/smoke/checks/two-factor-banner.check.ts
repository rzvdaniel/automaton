import { createHmac } from 'node:crypto'
import { mkdirSync } from 'node:fs'
import { join } from 'node:path'
import { expect, test } from '@playwright/test'
import { goTo, signIn } from '../accounts'

const dir = process.env.AUTOMATON_SMOKE_DIR || 'smoke-results'
const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'

function totp(secret: string, stepOffset = 0): string {
  let bits = ''
  for (const c of secret) bits += alphabet.indexOf(c).toString(2).padStart(5, '0')
  const key = Buffer.from(bits.match(/.{8}/g)!.map((b) => parseInt(b, 2)))
  const counter = Buffer.alloc(8)
  counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 30000) + stepOffset))
  const h = createHmac('sha1', key).update(counter).digest()
  const o = h[h.length - 1] & 15
  const n = (h.readUInt32BE(o) & 0x7fffffff) % 1_000_000
  return String(n).padStart(6, '0')
}

const banner = '[data-testid=two-factor-banner]'

test('a user without two-factor sees the banner and stops seeing it after turning it on', async ({ browser }) => {
  test.setTimeout(240_000)
  mkdirSync(dir, { recursive: true })
  const page = await signIn(browser, 'USER')
  await goTo(page, '/home')
  await expect(page.locator(banner)).toBeVisible({ timeout: 20_000 })
  await page.screenshot({ path: join(dir, 'two-factor-banner.png'), fullPage: true })
  await page.locator('[data-testid=two-factor-banner-setup]').click()
  await expect(page.locator('[data-testid=two-factor-state]')).toHaveText('Two-factor: off')

  await page.locator('[data-testid=two-factor-start]').click()
  const secret = (await page.locator('[data-testid=two-factor-secret]').innerText()).trim()
  await page.locator('[data-testid=two-factor-code]').fill(totp(secret))
  await page.locator('[data-testid=two-factor-confirm]').click()
  await expect(page.locator('[data-testid=two-factor-codes] li')).toHaveCount(10)
  await page.locator('#two-factor-saved').check()
  await page.locator('[data-testid=two-factor-done]').click()
  await expect(page.locator('[data-testid=two-factor-state]')).toHaveText('Two-factor: on')

  try {
    await goTo(page, '/home')
    await expect(page.locator('.home-head__title')).toBeVisible({ timeout: 20_000 })
    await expect(page.locator(banner)).toHaveCount(0)
  } finally {
    const wait = 30000 - (Date.now() % 30000) + 500
    await new Promise((r) => setTimeout(r, wait))
    await goTo(page, '/settings')
    await page.locator('[data-testid=two-factor-disable]').click()
    await page.locator('[data-testid=two-factor-code]').fill(totp(secret))
    await page.locator('[data-testid=two-factor-step-up-submit]').click()
    await expect(page.locator('[data-testid=two-factor-state]')).toHaveText('Two-factor: off')
  }
})
