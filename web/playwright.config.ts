import { defineConfig, devices } from '@playwright/test'

const port = Number(process.env.PORCHLIGHT_E2E_PORT ?? 5180)

export default defineConfig({
  testDir: './e2e',
  timeout: 120_000,
  expect: { timeout: 20_000 },
  fullyParallel: false,
  workers: 1,
  reporter: [['list']],
  use: {
    baseURL: `http://localhost:${port}`,
    trace: 'retain-on-failure',
  },
  projects: [{ name: 'chromium', use: { ...devices['Desktop Chrome'] } }],
  webServer: {
    // Build the web app into the host's wwwroot, then start the host on a fresh database.
    command: 'pnpm build && bash e2e/start-host.sh',
    url: `http://localhost:${port}/health`,
    timeout: 240_000,
    reuseExistingServer: false,
    stdout: 'ignore',
    stderr: 'pipe',
  },
})
