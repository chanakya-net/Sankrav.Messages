import { navigate, expect, test } from './fixtures';

test('browsing applications with older MFA only requests verification when opening balances', async ({ page }) => {
  const targets: string[] = [];
  await page.route('**/v1/session/proofs', route => {
    targets.push(route.request().postDataJSON().target);
    return route.fulfill({ status: 409, json: { error: 'ReauthenticationRequired' } });
  });
  await page.clock.install();
  await page.goto('/applications');
  const application = page.getByRole('combobox', { name: 'Application' });
  await expect(page.getByRole('heading', { name: 'garage' })).toBeVisible();
  await application.selectOption('retail');
  await expect(page.getByRole('heading', { name: 'retail' })).toBeVisible();
  const refresh = page.waitForResponse('**/v1/applications');
  await page.clock.fastForward(41000);
  await refresh;
  await expect(application).toHaveValue('retail');
  await expect(page.getByRole('alert')).toHaveCount(0);
  await expect(page.getByText(/Protected financial details/)).toHaveCount(0);
  expect(targets).toEqual([]);

  await page.getByRole('button', { name: 'View balances' }).click();
  await expect(page.getByRole('button', { name: 'Verify with Sankrav Account' })).toBeVisible();
  await expect(application).toHaveValue('retail');
  expect(targets).toEqual(['/v1/applications/retail/budget']);
  await navigate(page, 'Applications');
  await expect(page.getByRole('heading', { name: 'retail' })).toBeVisible();
  await expect(page.getByRole('alert')).toHaveCount(0);
  expect(targets).toHaveLength(1);
});

test('a confirmed access change still requires recent verification', async ({ page }) => {
  const targets: string[] = [];
  await page.route('**/v1/session/proofs', route => {
    targets.push(route.request().postDataJSON().target);
    return route.fulfill({ status: 409, json: { error: 'ReauthenticationRequired' } });
  });
  await page.goto('/applications');
  await page.getByLabel('Access reason').fill('Operator review');
  await page.getByRole('button', { name: 'Disable product' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Disable' }).click();
  await expect(page.getByRole('button', { name: 'Verify with Sankrav Account' })).toBeVisible();
  expect(targets).toEqual(['/v1/applications/garage/access']);
});

test('View balances opens the selected budget and leaving it stops financial refreshes', async ({ page }) => {
  const targets: string[] = [];
  await page.route('**/v1/session/proofs', route => {
    targets.push(route.request().postDataJSON().target);
    return route.fallback();
  });
  await page.route('**/v1/applications/retail/budget', route => route.fulfill({
    json: { period: null, nextReset: null, pricingUnavailable: 0, rates: [], oldestReservations: [] },
  }));
  await page.route('**/v1/statements', route => route.fulfill({ json: [] }));
  await page.goto('/applications');
  const application = page.getByRole('combobox', { name: 'Application' });
  await application.selectOption('retail');
  await page.getByRole('button', { name: 'View balances' }).click();
  await expect(page).toHaveURL(/\/budgets$/);
  await expect(application).toHaveValue('retail');
  const funds = page.getByRole('heading', { name: 'Full-period funds (INR)' });
  await expect(funds).toBeVisible();
  await navigate(page, 'Applications');
  await expect(funds).toHaveCount(0);
  await expect(application).toHaveValue('retail');
  await application.selectOption('garage');
  await expect(page.getByRole('heading', { name: 'garage' })).toBeVisible();
  expect(targets).toEqual(['/v1/applications/retail/budget', '/v1/statements']);
});

test('product access button lines up with the reason input and wraps on small screens', async ({ page }) => {
  await page.goto('/applications');
  const reason = page.getByLabel('Access reason');
  const action = page.getByRole('button', { name: 'Disable product' });
  await expect(reason).toBeVisible();
  await page.evaluate(() => document.fonts.ready);
  for (const width of [1440, 412, 320]) {
    await page.setViewportSize({ width, height: 860 });
    await expect(page.getByRole('button', { name: 'Open navigation' })).toHaveCount(width <= 960 ? 1 : 0);
    const field = await reason.boundingBox();
    const button = await action.boundingBox();
    if (!field || !button) throw new Error('Missing access controls');
    if (width > 320) {
      expect(Math.abs(field.y - button.y)).toBeLessThan(1);
      expect(Math.abs(field.height - button.height)).toBeLessThan(1);
    } else {
      expect(button.y).toBeGreaterThanOrEqual(field.y + field.height);
      expect(Math.abs(button.x - field.x)).toBeLessThan(1);
    }
    expect(button.x + button.width).toBeLessThanOrEqual(width);
  }
});
