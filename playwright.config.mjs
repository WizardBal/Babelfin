import { defineConfig, devices } from '@playwright/test';

export default defineConfig({
    testDir: './tools/tests/browser',
    timeout: 30_000,
    retries: 0,
    reporter: [['list']],
    use: {
        trace: 'off',
    },
    projects: [
        {
            name: 'chromium-desktop',
            use: { ...devices['Desktop Chrome'] },
        },
        {
            name: 'firefox-desktop',
            use: { ...devices['Desktop Firefox'] },
        },
        {
            name: 'webkit-desktop',
            use: { ...devices['Desktop Safari'] },
        },
        {
            name: 'chromium-mobile',
            use: { ...devices['Pixel 5'] },
        },
        {
            name: 'webkit-mobile',
            use: { ...devices['iPhone 13'] },
        },
    ],
});
