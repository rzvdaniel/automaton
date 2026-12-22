import { mkdirSync } from 'node:fs'
import { join } from 'node:path'
import { expect, test } from '@playwright/test'
import { goTo, signIn } from '../accounts'

// Read-only: the server's answers about the private repository are made up here, and nothing is installed.
const dir = process.env.AUTOMATON_SMOKE_DIR || 'smoke-results'

test('Install window reads a private repository with the saved token', async ({ browser }) => {
  const page = await signIn(browser, 'ADMIN')
  const commit = 'a'.repeat(40)
  await page.route('**/api/user/secrets', (route) => route.fulfill({ json: [{ name: 'GIT_ACCESS_TOKEN', version: 1, updatedAtUtc: '2026-12-22T00:00:00Z' }] }))
  await page.route('**/api/catalog/resolve*', (route) => new URL(route.request().url()).searchParams.get('tokenSecret')
    ? route.fulfill({ json: { repo: 'acme/private-game', folder: '', commit } })
    : route.fulfill({ status: 400, json: { message: 'not found' } }))
  await page.route('**/api/catalog/install-source*', (route) => route.fulfill({ json: { name: 'Private game', summary: 'An example', repo: 'acme/private-game', folder: '', commit, application: {} } }))
  await goTo(page, '/apps/catalog')
  mkdirSync(dir, { recursive: true })
  await page.getByRole('button', { name: 'Install from URL' }).click()
  await page.getByRole('textbox', { name: 'Git address' }).fill('https://github.com/acme/private-game')
  await page.screenshot({ path: join(dir, 'git-window.png') })
  await page.getByRole('button', { name: 'Continue' }).click()
  await expect(page.getByTestId('install-private')).toBeVisible()
  await page.getByTestId('install-private').scrollIntoViewIfNeeded()
  await page.screenshot({ path: join(dir, 'install-private.png') })
})
