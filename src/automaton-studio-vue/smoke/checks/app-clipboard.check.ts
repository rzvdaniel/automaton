import { expect, test } from '@playwright/test'
import { goTo, signIn } from '../accounts'

test('an app inside Studio can write to the clipboard', async ({ browser }) => {
  const page = await signIn(browser, 'ADMIN')
  await goTo(page, '/apps')
  const app = page.locator('a[href^="/apps/"]:not([href*="catalog"]):not([href*="install"])').first()
  await app.waitFor({ timeout: 15_000 }).catch(() => {})
  test.skip((await app.count()) === 0, 'the server has no apps')
  const id = /^\/apps\/([^/?#]+)/.exec((await app.getAttribute('href')) ?? '')![1]
  await page.context().route(/^https?:\/\/app-[^/]+\.apps\./, (route) =>
    route.fulfill({ contentType: 'text/html', body: '<!doctype html><title>app</title><body></body>' }),
  )
  await goTo(page, `/apps/${id}/application`)
  await page.context().grantPermissions(['clipboard-read', 'clipboard-write'], { origin: new URL(page.url()).origin })
  const frame = page.locator('iframe.runtime-iframe')
  test.skip(!(await frame.waitFor({ timeout: 20_000 }).then(() => true, () => false)), 'the app is not shown inside Studio')
  expect(await frame.getAttribute('allow')).toContain('clipboard-write')
  const text = `clipboard-check-${Date.now()}`
  const inner = page.frames().find((f) => f.url().startsWith('http') && f !== page.mainFrame())!
  await page.context().grantPermissions(['clipboard-read', 'clipboard-write'], { origin: new URL(inner.url()).origin })
  await inner.evaluate((t) => {
    const b = document.createElement('button')
    b.id = 'copy-check'
    b.textContent = 'copy'
    b.style.cssText = 'position:fixed;top:0;left:0;width:200px;height:100px;z-index:99999'
    b.onclick = () => navigator.clipboard.writeText(t).then(() => { document.title = 'ok' }, (e) => { document.title = String(e) })
    document.body.append(b)
  }, text)
  await inner.locator('#copy-check').click()
  await expect.poll(() => inner.evaluate(() => document.title)).toBe('ok')
})
