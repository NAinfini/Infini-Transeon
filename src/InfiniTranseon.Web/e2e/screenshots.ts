// Review screenshots of each main-flow step in light and dark (npm run screenshots). Not a test.
import { test, type Page } from '@playwright/test';
import path from 'node:path';

const outDir = process.env.SCREENSHOT_DIR ?? path.resolve('screenshots');

for (const theme of ['light', 'dark'] as const) {
  test(`screens ${theme}`, async ({ page }) => {
    const lang = process.env.SCREENSHOT_LANG ?? 'en-US';
    const suffix = lang === 'en-US' ? theme : `${theme}-${lang}`;
    const shot = (name: string) => page.screenshot({ path: path.join(outDir, `${name}-${suffix}.png`) });
    await page.emulateMedia({ colorScheme: theme });
    await page.goto(`/?mock=1&profiles=1&lang=${lang}`);
    await page.getByRole('listitem').first().waitFor();
    await page.getByRole('listitem').filter({ hasText: 'Elden Ring' }).click();
    await shot('step1');

    await page.locator('.panel-foot .btn-primary').click();
    await page.locator('.segmented button').nth(1).click();
    await drawArea(page);
    await shot('step2');

    await page.locator('.panel-foot .btn-primary').click();
    await page.locator('.service-option').first().click();
    await page.locator('input[type=password]').fill('secret');
    await shot('step3');
    await page.locator('form.key-row button[type=submit]').click();
    await page.getByTestId('key-saved').waitFor();
    await page.locator('.row-actions .btn').first().click();
    await page.getByTestId('test-result').waitFor();
    await shot('step3-ready');

    await page.locator('.panel-foot .btn-primary').click();
    await page.getByTestId('running-panel').waitFor();
    await page.locator('.running .pulse:not(.paused)').waitFor();
    await shot('running');

    await page.locator('.topbar .btn').click();
    await page.locator('.region-card').first().waitFor();
    await page.screenshot({ path: path.join(outDir, `advanced-profiles-${suffix}.png`), fullPage: true });
    await page.locator('.region-card select').filter({ has: page.locator('option[value=Solid]') }).first().selectOption('Solid');
    await page.screenshot({ path: path.join(outDir, `advanced-profiles-solid-${suffix}.png`), fullPage: true });

    await page.goto(`/?mock=1&update=unsigned&lang=${lang}`);
    await page.getByTestId('update-prompt').locator('h2').waitFor();
    await shot('update-prompt');
  });
}

test('screens high-contrast', async ({ page }) => {
  await page.emulateMedia({ forcedColors: 'active', colorScheme: 'dark' });
  await page.goto('/?mock=1&profiles=1');
  await page.getByRole('listitem').filter({ hasText: 'Elden Ring' }).click();
  await page.screenshot({ path: path.join(outDir, 'step1-high-contrast.png') });
});

async function drawArea(page: Page) {
  const stage = page.getByTestId('region-stage');
  await stage.locator('img').waitFor();
  const box = (await stage.boundingBox())!;
  await page.mouse.move(box.x + box.width * 0.08, box.y + box.height * 0.71);
  await page.mouse.down();
  await page.mouse.move(box.x + box.width * 0.92, box.y + box.height * 0.95, { steps: 8 });
  await page.mouse.up();
}
