import { mkdirSync } from 'node:fs'
import { join } from 'node:path'
import { expect, test, type Page } from '@playwright/test'
import { credentials, goTo, signIn } from '../accounts'
import { nextStep, secretFrom, totp } from '../totp'

const dir = process.env.AUTOMATON_SMOKE_DIR || 'smoke-results'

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
  const secret = secretFrom(await page.locator('[data-testid=two-factor-secret]').innerText())
  await expect(page.locator('[data-testid=two-factor-setup] img')).toBeVisible()
  await page.locator('[data-testid=two-factor-code]').fill(totp(secret))
  await page.locator('[data-testid=two-factor-confirm]').click()
  await expect(page.locator('[data-testid=two-factor-codes]')).toBeVisible()
  await page.screenshot({ path: join(dir, 'two-factor-codes.png'), fullPage: true })
  await page.locator('[data-testid=two-factor-saved]').click()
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
