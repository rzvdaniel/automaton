import { execSync } from 'node:child_process'
import { mkdirSync } from 'node:fs'
import { join } from 'node:path'
import { expect, request, test, type Browser, type Page } from '@playwright/test'
import { credentials, goTo, signIn } from '../accounts'
import { nextStep, secretFrom, totp } from '../totp'

// Needs: AUTOMATON_TEST_STUDIO_URL (Studio), AUTOMATON_COMPANY_API_URL (the API, another host name),
// AUTOMATON_COMPANY_TENANT / _CLIENT_ID / _CLIENT_SECRET / _PERSON_EMAIL (what the provider knows),
// AUTOMATON_COMPANY_PROVIDER_URL (the provider's address) and AUTOMATON_COMPANY_STOP_PROVIDER (a command that stops it).
// The administrator comes from AUTOMATON_TEST_ADMIN_EMAIL / _PASSWORD. Nothing secret is printed.
const rateLimitWindowMs = 61_000
const dir = process.env.AUTOMATON_SMOKE_DIR || 'smoke-results'

function need(name: string): string {
  const value = process.env[name]
  if (!value) throw new Error(`${name} is not set`)
  return value
}

async function inviteThePerson(apiUrl: string, personEmail: string): Promise<void> {
  const { email, password } = credentials('ADMIN')
  const api = await request.newContext({ baseURL: apiUrl })
  const login = await api.post('/api/Account/LoginUser', { data: { email, password } })
  expect(login.ok(), 'the administrator signs in over the API').toBeTruthy()
  const { accessToken } = await login.json()
  const invite = await api.post('/api/admin/users/invite', { data: { email: personEmail, name: 'Company Person' }, headers: { Authorization: `Bearer ${accessToken}` } })
  expect([200, 201, 400, 409], 'the invitation is created, or the person already exists').toContain(invite.status())
  await api.dispose()
}

async function saveAndTest(page: Page, apiUrl: string): Promise<void> {
  await goTo(page, '/settings#company')
  await expect(page.locator('[data-testid=company-sign-in-settings]')).toBeVisible()
  await expect(page.locator('[data-testid=redirect-url-signin]')).toHaveText(`${apiUrl}/api/Account/company/callback`)
  await expect(page.locator('[data-testid=redirect-url-test]')).toHaveText(`${apiUrl}/api/Account/company/test/callback`)
  await page.locator('[data-testid=provider-microsoft]').check()
  await page.locator('#company-tenant').fill(need('AUTOMATON_COMPANY_TENANT'))
  await page.locator('#company-client').fill(need('AUTOMATON_COMPANY_CLIENT_ID'))
  await page.locator('#company-secret').fill(need('AUTOMATON_COMPANY_CLIENT_SECRET'))
  await page.locator('[data-testid=save]').click()
  await expect(page.locator('[data-testid=company-state]')).toHaveText('Waiting for a test')
  await page.locator('[data-testid=test]').click()
  await expect(page.locator('[data-testid=test-passed]')).toBeVisible({ timeout: 30_000 })
  await expect(page.locator('[data-testid=company-state]')).toHaveText('On')
}

async function enableTwoFactor(page: Page): Promise<string> {
  await goTo(page, '/settings')
  await page.locator('[data-testid=two-factor-start]').click()
  const secret = secretFrom(await page.locator('[data-testid=two-factor-secret]').innerText())
  await page.locator('[data-testid=two-factor-code]').fill(totp(secret))
  await expect(page.locator('[data-testid=two-factor-codes]')).toBeVisible()
  await page.locator('[data-testid=two-factor-saved]').click()
  await page.locator('[data-testid=two-factor-done]').click()
  await expect(page.locator('[data-testid=two-factor-state]')).toHaveText('Two-factor: on')
  return secret
}

async function invitedPersonSignsIn(browser: Browser): Promise<void> {
  const page = await (await browser.newContext()).newPage()
  await page.goto('/login')
  await page.locator('[data-testid=company-sign-in]').click()
  await expect(page).not.toHaveURL(/\/login|\/signin|\/change-password/, { timeout: 30_000 })
  await page.screenshot({ path: join(dir, 'company-person-signed-in.png') })
  await page.context().close()
}

async function administratorSignsInWithPassword(browser: Browser, secret: string): Promise<Page> {
  const { email, password } = credentials('ADMIN')
  const page = await (await browser.newContext()).newPage()
  await page.goto('/login?password=1')
  await page.locator('input[type=email], #email').fill(email)
  await page.locator('#password').fill(password)
  await page.locator('button[type=submit]').click()
  await expect(page.locator('[data-test=two-factor-challenge]')).toBeVisible({ timeout: 20_000 })
  await page.locator('[data-test=two-factor-input]').fill(totp(secret))
  await page.locator('[data-test=two-factor-submit]').click({ timeout: 2000 }).catch(() => {})
  await expect(page).not.toHaveURL(/\/login|\/two-factor/, { timeout: 20_000 })
  return page
}

async function providerIsDown(): Promise<boolean> {
  try {
    await fetch(`${need('AUTOMATON_COMPANY_PROVIDER_URL')}/${need('AUTOMATON_COMPANY_TENANT')}/v2.0/.well-known/openid-configuration`, { signal: AbortSignal.timeout(5000) })
    return false
  } catch {
    return true
  }
}

test('with company sign-in off, no page logs an error or a failed request', async ({ browser }) => {
  const admin = await signIn(browser, 'ADMIN')
  const problems: string[] = []
  admin.on('console', (message) => { if (message.type() === 'error') problems.push(`console: ${message.text()}`) })
  admin.on('response', (response) => { if (response.status() >= 400) problems.push(`${response.status()} ${response.url()}`) })
  for (const path of ['/login', '/apikeys', '/settings']) {
    await goTo(admin, path)
    await admin.waitForLoadState('networkidle')
  }
  expect(problems).toEqual([])
})

test('an invited person signs in through the provider, and an administrator still signs in with the provider stopped', async ({ browser }) => {
  mkdirSync(dir, { recursive: true })
  const apiUrl = need('AUTOMATON_COMPANY_API_URL').replace(/\/$/, '')
  expect(new URL(apiUrl).host, 'Studio and the API are on two host names').not.toBe(new URL(need('AUTOMATON_TEST_STUDIO_URL')).host)
  await inviteThePerson(apiUrl, need('AUTOMATON_COMPANY_PERSON_EMAIL'))

  const admin = await signIn(browser, 'ADMIN')
  await saveAndTest(admin, apiUrl)
  const secret = await enableTwoFactor(admin)
  await invitedPersonSignsIn(browser)

  execSync(need('AUTOMATON_COMPANY_STOP_PROVIDER'), { stdio: 'ignore' })
  expect(await providerIsDown(), 'the provider is stopped').toBe(true)
  await nextStep()
  await admin.waitForTimeout(rateLimitWindowMs)
  const again = await administratorSignsInWithPassword(browser, secret)
  await again.screenshot({ path: join(dir, 'company-admin-signed-in-provider-down.png') })

  await again.waitForTimeout(rateLimitWindowMs)
  await goTo(again, '/settings')
  await again.locator('[data-testid=two-factor-disable]').click()
  await again.locator('[data-testid=two-factor-code]').fill(totp(secret))
  await again.locator('[data-testid=two-factor-step-up-submit]').click({ timeout: 2000 }).catch(() => {})
  await expect(again.locator('[data-testid=two-factor-state]')).toHaveText('Two-factor: off')
})
