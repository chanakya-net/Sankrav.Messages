import { expect, id, path, revision, test } from './fixtures';

test('MFA enrollment interruption points to central account settings without retrying', async ({ page }) => {
  await page.goto('/sign-in?error=mfa_enrollment');
  await expect(page.getByText(/Enroll an authenticator/)).toBeVisible();
  await expect(page.getByRole('link', { name: 'Manage Sankrav Account security' }))
    .toHaveAttribute('href', 'https://accounts.test/Account/Security');
  await expect(page).toHaveURL('/sign-in');
  expect(await page.evaluate(() => sessionStorage.getItem('mb.identity.tab'))).toBeNull();
});

test('a completion in a different tab cannot finish a prior sign-in', async ({ page }) => {
  await page.goto('/sign-in?complete=1');
  await expect(page.getByText(/another tab or has expired/)).toBeVisible();
  await expect(page.getByRole('button', { name: 'Continue with Sankrav Account' })).toBeEnabled();
  await expect(page).toHaveURL('/sign-in');
});

test('stale operation proof never submits the reviewed command after fresh sign-in', async ({ page }) => {
  const data = { revision: { ...revision, status: 'Draft' }, issues: [], operation: null };
  await page.route('**' + path, route => route.fulfill({ json: data }));
  let commandCount = 0;
  await page.route('**' + path + '/submit', route => {
    commandCount++;
    return route.fulfill({ status: 202 });
  });
  await page.route('**/v1/session/proofs', route => {
    const proof = route.request().postDataJSON();
    if (proof.target === path + '/submit') {
      expect(JSON.parse(proof.body)).toEqual({ version: revision.version });
      return route.fulfill({ status: 409, json: { error: 'ReauthenticationRequired' } });
    }
    return route.fulfill({ json: { grant: 'initial-proof', expires: 'later' } });
  });
  await page.route('https://accounts.test/connect/authorize?*', route => route.fulfill({
    contentType: 'text/html',
    body: '<!doctype html><meta http-equiv="refresh" content="0; url=https://admin.test/sign-in?complete=1">',
  }));
  await page.route('**/auth/identity/start', route => {
    expect(route.request().postDataJSON().requireMfa).toBe(true);
    expect(route.request().postDataJSON().forceFresh).toBe(true);
    return route.fulfill({ json: { navigationUrl: 'https://accounts.test/connect/authorize?state=synthetic' } });
  });
  await page.route('**/auth/identity/complete', route => route.fulfill({
    json: { outcome: 'authenticated', returnPage: '/templates' },
  }));
  await page.goto('/templates?revision=' + id);
  await page.locator('#submit').click();
  await page.getByRole('dialog').getByText('Submit', { exact: true }).click();
  await expect(page.getByRole('button', { name: 'Verify with Sankrav Account' })).toBeVisible();
  expect(commandCount).toBe(0);
  await page.getByRole('button', { name: 'Verify with Sankrav Account' }).click();
  await page.getByRole('dialog').getByText('Verify', { exact: true }).click();
  await expect(page).toHaveURL('/templates');
  await expect(page.getByRole('heading', { name: 'Templates' })).toBeVisible();
  expect(commandCount).toBe(0);
});

test('verification interruption hides a draft but preserves it after the same session is confirmed', async ({ page }) => {
  await page.goto('/templates');
  await page.locator('#new').click();
  await page.getByRole('button', { name: 'Next', exact: true }).click();
  await page.locator('#body').fill('Unsaved private synthetic content');
  await page.getByRole('button', { name: 'Next', exact: true }).click();
  await page.getByRole('button', { name: 'Next', exact: true }).click();
  await page.route('**/v1/template-preview', route => route.fulfill({
    status: 503, json: { error: 'Identity verification unavailable.', accessUnavailable: true },
  }), { times: 1 });
  await page.locator('#validate').click();
  await expect(page.getByRole('alert')).toContainText('temporarily unavailable');
  await expect(page.locator('#body')).not.toBeVisible();
  await page.getByRole('button', { name: 'Reload saved state' }).click();
  await expect(page.getByRole('alert')).toHaveCount(0);
  await expect(page.locator('#body')).toHaveValue('Unsaved private synthetic content');
});

test('pending shared sign-out clears local access and does not reopen dashboard', async ({ page }) => {
  await page.route('**/auth/sign-out', route => route.fulfill({ json: { pending: true } }));
  await page.goto('/templates');
  await page.getByRole('button', { name: 'Account menu' }).click();
  await page.getByRole('button', { name: 'Sign out on this device' }).click();
  await page.getByRole('dialog').getByText('Sign out', { exact: true }).click();
  await expect(page.getByText(/Shared Sankrav session termination is pending/)).toBeVisible();
  await expect(page.getByRole('button', { name: 'Continue with Sankrav Account' })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Overview' })).toHaveCount(0);
});

test('an interrupted sign-out stays signed out locally after reload until explicit retry', async ({ page }) => {
  let signouts = 0;
  await page.route('**/auth/sign-out', route => {
    signouts++;
    if (signouts === 2) expect(route.request().headers()['x-csrf']).toBe('local-logout-token');
    return signouts === 1 ? route.fulfill({ status: 503 }) : route.fulfill({ json: { pending: false } });
  });
  await page.goto('/templates');
  await page.getByRole('button', { name: 'Account menu' }).click();
  await page.getByRole('button', { name: 'Sign out on this device' }).click();
  await page.getByRole('dialog').getByText('Sign out', { exact: true }).click();
  await expect(page.getByRole('button', { name: 'Retry sign-out' })).toBeEnabled();
  await page.reload();
  await expect(page.getByRole('button', { name: 'Retry sign-out' })).toBeEnabled();
  await expect(page.getByRole('button', { name: 'Overview' })).toHaveCount(0);
  expect(signouts).toBe(1);
  await page.getByRole('button', { name: 'Retry sign-out' }).click();
  await expect(page.getByRole('button', { name: 'Continue with Sankrav Account' })).toBeVisible();
  expect(signouts).toBe(2);
});
