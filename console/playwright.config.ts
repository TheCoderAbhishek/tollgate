import { defineConfig, devices } from "@playwright/test";

// End-to-end tests run against a running stack: `docker compose up --build --wait`, then `npm run e2e`.
// Locally they can use an installed Chrome (PW_CHANNEL=chrome), so no browser download is needed; CI installs Chromium.
export default defineConfig({
  testDir: "e2e",
  timeout: 90_000,
  expect: { timeout: 10_000 },
  fullyParallel: false,
  workers: 1,
  retries: process.env.CI ? 1 : 0,
  reporter: process.env.CI ? [["list"], ["html", { open: "never" }]] : "list",
  use: {
    baseURL: process.env.TOLLGATE_URL ?? "http://localhost:8090",
    viewport: { width: 1440, height: 900 },
    trace: "retain-on-failure",
    screenshot: "only-on-failure",
    // PW_SLOWMO=400 with PW_VIDEO=1 records a watchable demonstration video (e2e/demo.spec.ts)
    launchOptions: { slowMo: Number(process.env.PW_SLOWMO ?? 0) },
  },
  projects: [{ name: "chromium", use: { ...devices["Desktop Chrome"], viewport: { width: 1440, height: 900 }, channel: process.env.PW_CHANNEL || undefined } }],
});
