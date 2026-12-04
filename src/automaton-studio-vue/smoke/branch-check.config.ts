import { defineConfig } from '@playwright/test'

// Runs one check file against a branch's Studio served on loopback by scripts/agent-studio-check.sh.
// AUTOMATON_BRANCH_CHECK names the check file; screenshots go to AUTOMATON_SMOKE_DIR.
export default defineConfig({
  testDir: './checks',
  testMatch: '**/*.check.ts',
  outputDir: process.env.AUTOMATON_SMOKE_DIR ? `${process.env.AUTOMATON_SMOKE_DIR}/.playwright` : './smoke-results/.playwright',
  workers: 1, // one browser at a time
  retries: 0,
  timeout: 90_000,
  reporter: [['list']],
  use: {
    baseURL: process.env.AUTOMATON_TEST_STUDIO_URL,
    headless: true,
    launchOptions: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE ? { executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE } : {},
  },
})
