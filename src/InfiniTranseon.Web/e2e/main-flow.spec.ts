import { expect, test } from '@playwright/test';

// The main user flow end to end against the mock backend: pick a window, draw an area, set up a
// translation service inline, start, see the running panel, stop.
test('three-step main flow starts and stops translation', async ({ page }) => {
  await page.goto('/?mock=1&lang=en-US');

  // Step 1: pick the game window.
  await page.getByRole('listitem').filter({ hasText: 'Persona 5 Royal' }).click();
  await page.getByRole('button', { name: 'Continue' }).click();

  // Step 2: draw one area by dragging on the still frame.
  await page.getByRole('button', { name: 'Draw areas' }).click();
  const stage = page.getByTestId('region-stage');
  await expect(stage.locator('img')).toBeVisible();
  const box = (await stage.boundingBox())!;
  await page.mouse.move(box.x + box.width * 0.1, box.y + box.height * 0.7);
  await page.mouse.down();
  await page.mouse.move(box.x + box.width * 0.5, box.y + box.height * 0.8, { steps: 5 });
  await page.mouse.move(box.x + box.width * 0.9, box.y + box.height * 0.93, { steps: 5 });
  await page.mouse.up();
  await expect(stage.locator('.rect')).toHaveCount(1);
  await page.getByRole('button', { name: 'Continue' }).click();

  // Step 3: no service is ready, so set one up inline: key, save, test.
  const start = page.getByRole('button', { name: 'Start translating', exact: true });
  await expect(start).toBeDisabled();
  await page.getByRole('button', { name: /^DeepL/ }).click();
  await page.getByLabel(/API key · DeepL/).fill('test-key-123');
  await page.getByRole('button', { name: 'Save key' }).click();
  await expect(page.getByTestId('key-saved')).toBeVisible();
  await page.getByRole('button', { name: 'Test', exact: true }).click();
  await expect(page.getByTestId('test-result')).toContainText('Hello, adventurer.');

  await start.click();
  const running = page.getByTestId('running-panel');
  await expect(running).toContainText('Translating Persona 5 Royal');
  await expect(page.getByTestId('runtime-status')).toContainText('Translating');

  await running.getByRole('button', { name: 'Stop' }).click();
  await expect(running).toBeHidden();
  await expect(page.getByTestId('runtime-status')).toContainText('Not translating');
  // The profile just created is offered for one-click start next time.
  await expect(page.getByRole('button', { name: 'Start Persona 5 Royal' })).toBeEnabled();
});
