import { createHmac } from 'node:crypto'
import { mkdirSync } from 'node:fs'
import { join } from 'node:path'
import { expect, test, type Page } from '@playwright/test'
import { credentials, goTo, signIn } from '../accounts'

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

async function nextStep(): Promise<void> {
  const wait = 30000 - (Date.now() % 30000) + 500
  await new Promise((r) => setTimeout(r, wait))
}

async function passwordStep(page: Page): Promise<void> {
  const { email, password } = credentials('USER')
  await page.goto('/login')
  await page.locator('input[type=email], #email').fill(email)
  await page.locator('#password').fill(password)
  await page.locator('button[type=submit]').click()
  await expect(page.locator('[data-test=two-factor-challenge]')).toBeVisible({ timeout: 20_000 })
}

test('a user turns on two-factor, signs in with a code, and a wrong code is refused', async ({ browser }) => {
  test.setTimeout(240_000)
  mkdirSync(dir, { recursive: true })
  const page = await signIn(browser, 'USER')
  await goTo(page, '/settings')
  await expect(page.locator('[data-testid=two-factor-state]')).toHaveText('Two-factor: off')

  await page.locator('[data-testid=two-factor-start]').click()
  const secret = (await page.locator('[data-testid=two-factor-secret]').innerText()).trim()
  await expect(page.locator('[data-testid=two-factor-setup] img')).toBeVisible()
  await page.locator('[data-testid=two-factor-code]').fill(totp(secret))
  await page.locator('[data-testid=two-factor-confirm]').click()
  await expect(page.locator('[data-testid=two-factor-codes] li')).toHaveCount(10)
  await page.screenshot({ path: join(dir, 'two-factor-codes.png'), fullPage: true })
  await page.locator('#two-factor-saved').check()
  await page.locator('[data-testid=two-factor-done]').click()
  await expect(page.locator('[data-testid=two-factor-state]')).toHaveText('Two-factor: on')

  try {
    await nextStep()
    const second = await (await browser.newContext()).newPage()
    await passwordStep(second)
    await second.locator('[data-test=two-factor-input]').fill('000000')
    await second.locator('[data-test=two-factor-submit]').click()
    await expect(second.locator('[data-test=two-factor-error]')).toContainText('Code not accepted')
    await second.screenshot({ path: join(dir, 'two-factor-wrong-code.png'), fullPage: true })
    await second.locator('[data-test=two-factor-input]').fill(totp(secret))
    await second.locator('[data-test=two-factor-submit]').click()
    await expect(second).not.toHaveURL(/\/login|\/two-factor/, { timeout: 20_000 })
    await second.context().close()
  } finally {
    await nextStep()
    await page.reload().catch(() => {})
    await goTo(page, '/settings')
    await page.locator('[data-testid=two-factor-disable]').click()
    await page.locator('[data-testid=two-factor-code]').fill(totp(secret))
    await page.locator('[data-testid=two-factor-step-up-submit]').click()
    await expect(page.locator('[data-testid=two-factor-state]')).toHaveText('Two-factor: off')
  }
})
