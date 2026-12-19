import { defineConfig, devices } from '@playwright/test';

export default defineConfig({
  testDir: './tests/ui',
  outputDir: '.ui-audit/test-results',
  forbidOnly: Boolean(process.env['CI']),
  reporter: 'list',
  workers: 2,
  use: {
    baseURL: 'https://admin.test',
    browserName: 'chromium',
    launchOptions: { executablePath: process.env['MB_CHROMIUM'] },
    locale: 'en-IN',
    timezoneId: 'Asia/Kolkata',
    serviceWorkers: 'block',
    screenshot: 'only-on-failure',
    trace: 'retain-on-failure',
    actionTimeout: 6000,
  },
  projects: [
    { name: 'desktop', use: { viewport: { width: 1440, height: 900 } } },
    { name: 'mobile', use: { ...devices['Pixel 7'] } },
  ],
});
