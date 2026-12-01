import { defineConfig } from '@playwright/test';

export default defineConfig({
  testDir: './e2e',
  reporter: 'list',
  use: { baseURL: 'http://localhost:5179', viewport: { width: 1280, height: 800 } },
  webServer: {
    command: 'npx vite --port 5179 --strictPort',
    url: 'http://localhost:5179',
    reuseExistingServer: true,
    timeout: 60_000,
  },
  projects: [
    { name: 'e2e', testMatch: /.*\.spec\.ts/ },
    // Not a test: regenerates the review screenshots (npm run screenshots).
    { name: 'screenshots', testMatch: /screenshots\.ts/ },
  ],
});
