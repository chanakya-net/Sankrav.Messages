import { expect, test } from './fixtures';

for (const [outcome, notice] of [
  ['provisioning', 'Finishing account setup'],
  ['retry', 'Sign-in is temporarily unavailable'],
  ['denied', 'Messaging access could not be granted'],
]) {
  test('invitation completion offers safe recovery after ' + outcome + ' without replaying', async ({ page }) => {
    await page.addInitScript(() => sessionStorage.setItem('mb.identity.tab', 'original-tab'));
    await page.route('**/auth/identity/complete', route => route.fulfill({
      json: { outcome, returnPage: '/join', reference: 'private-reference' },
    }));
    await page.goto('/sign-in?complete=1');
    await expect(page.getByText(new RegExp(notice))).toBeVisible();
    await expect(page.getByRole('button', { name: 'Continue with Sankrav Account' })).toBeEnabled();
    await expect(page.locator('body')).not.toContainText(/private-reference|approval/i);
    expect(await page.evaluate(() => sessionStorage.getItem('mb.identity.tab'))).toBeNull();
  });
}

test('Identity unavailability never replays a handoff on refresh or ordinary login', async ({ page }) => {
  let starts = 0;
  await page.route('**/v1/session', route => route.fulfill({ status: 401 }));
  await page.route('**/auth/identity/invitation', route => {
    starts++;
    return route.fulfill({ status: 503 });
  });
  await page.route('**/auth/identity/start', route => {
    expect(Object.keys(route.request().postDataJSON()).sort()).toEqual(['forceFresh', 'requireMfa', 'returnPage', 'tabDigest']);
    expect(route.request().postDataJSON().returnPage).toBe('/templates');
    return route.fulfill({ status: 503, json: { error: 'Retry later' } });
  });
  await page.goto('/join#' + 'B'.repeat(243));
  await expect(page.getByRole('alert')).toContainText('Sign-in is temporarily unavailable');
  await page.reload();
  await page.getByRole('link', { name: 'Sign in to Sankrav Messaging' }).click();
  await page.getByRole('button', { name: 'Continue with Sankrav Account' }).click();
  await expect(page.getByRole('alert')).toContainText('Retry later');
  expect(starts).toBe(1);
});

test('a slow invitation callback shows only progress until a decision arrives', async ({ page }) => {
  await page.addInitScript(() => sessionStorage.setItem('mb.identity.tab', 'test-proof'));
  let release!: () => void;
  const response = new Promise<void>(resolve => {
    release = resolve;
  });
  await page.route('**/auth/identity/complete', async route => {
    await response;
    await route.fulfill({ json: { outcome: 'authenticated', returnPage: '/templates' } });
  });
  const completion = page.waitForRequest('**/auth/identity/complete');
  await page.goto('/sign-in?complete=1');
  await completion;
  await expect(page.getByText('Checking access…')).toBeVisible();
  await expect(page.locator('mb-sign-in')).toHaveCount(0);
  release();
  await expect(page.getByRole('heading', { name: 'Templates' })).toBeVisible();
});
