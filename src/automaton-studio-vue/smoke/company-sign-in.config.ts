import { defineConfig } from '@playwright/test'

// The company sign-in check (#2651): Studio and the API on two host names, a test provider with its own certificate.
// Every address and login comes from the environment; see checks/company-sign-in.check.ts.
export default defineConfig({
  testDir: './checks',
  testMatch: '**/company-sign-in.check.ts',
  outputDir: process.env.AUTOMATON_SMOKE_DIR ? `${process.env.AUTOMATON_SMOKE_DIR}/.playwright` : './smoke-results/.playwright',
  workers: 1,
  retries: 0,
  timeout: 150_000,
  reporter: [['list']],
  use: {
    baseURL: process.env.AUTOMATON_TEST_STUDIO_URL,
    headless: true,
    ignoreHTTPSErrors: true,
    screenshot: 'only-on-failure',
    launchOptions: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE ? { executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE } : {},
  },
})
