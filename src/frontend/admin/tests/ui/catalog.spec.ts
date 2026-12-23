import { createHash } from 'node:crypto';
import { navigate, catalog, expect, id, test } from './fixtures';

test('federated sign-in retry navigates and completes only with the original tab secret', async ({ page }) => {
  await page.route('**/v1/session', route => route.fulfill({ status: 401 }), { times: 1 });
  let digest = '';
  await page.route('https://accounts.test/connect/authorize?*', route => route.fulfill({
    contentType: 'text/html',
    body: '<!doctype html><meta http-equiv="refresh" content="0; url=https://admin.test/sign-in?complete=1">',
  }));
  await page.route('**/auth/identity/start', route => {
    const body = route.request().postDataJSON();
    expect(route.request().headers()['x-csrf']).toBe('anonymous');
    expect(Object.keys(body).sort()).toEqual(['forceFresh', 'requireMfa', 'returnPage', 'tabDigest']);
    digest = body.tabDigest;
    expect(digest).toMatch(/^[A-Za-z0-9_-]{43}$/);
    return route.fulfill({ json: { navigationUrl: 'https://accounts.test/connect/authorize?state=synthetic' } });
  });
  await page.route('**/auth/identity/start', route => route.fulfill({
    status: 503, json: { error: 'Identity service unavailable' },
  }), { times: 1 });
  await page.route('**/auth/identity/complete', route => {
    const body = route.request().postDataJSON();
    expect(createHash('sha256').update(body.tabSecret).digest('base64url')).toBe(digest);
    expect(route.request().headers()['x-csrf']).toBe('anonymous');
    return route.fulfill({ json: { outcome: 'authenticated', returnPage: '/templates' } });
  });
  await page.goto('/sign-in');
  const button = page.getByRole('button', { name: 'Continue with Sankrav Account' });
  await button.click();
  await expect(page.getByRole('alert')).toContainText('Identity service unavailable');
  await expect(page.getByLabel('Password')).toHaveCount(0);
  await button.click();
  await expect(page.getByRole('heading', { name: 'Templates' })).toBeVisible();
  await expect(page).toHaveURL('/templates');
  expect(await page.evaluate(() => sessionStorage.getItem('mb.identity.tab'))).toBeNull();
});

test('filter, page, deep-link and return with focus restored', async ({ page }) => {
  await page.route('**/v1/templates?*', route => route.fulfill({ json: { ...catalog, more: true } }));
  await page.goto('/templates?locale=en-IN');
  await page.locator('[name=search]').fill('Receipt');
  await page.getByRole('button', { name: /^Filters/ }).click();
  await page.locator('[name=application]').selectOption('retail');
  await page.getByText('Apply filters').click();
  await expect(page).toHaveURL(/application=retail/);
  await page.getByText('Next', { exact: true }).click();
  await expect(page).toHaveURL(/cursor=25/);
  await page.getByText('Previous').click();
  await expect(page).not.toHaveURL(/cursor/);
  const link = page.locator('[data-id]');
  await link.click();
  await expect(page).toHaveURL(new RegExp('revision=' + id));
  await expect(page.locator('#body')).toBeDisabled();
  await page.getByRole('button', { name: 'View history' }).click();
  await expect(page.getByText(/Created/)).toBeVisible();
  await page.locator('#back').click();
  await expect(link).toBeFocused();
  await page.getByText('Clear filters').click();
  await expect(page).toHaveURL('/templates');
  await expect(page.locator('[name=application]')).toHaveValue('');
});

test('session expiry clears the protected draft and returns to login', async ({ page }) => {
  await page.goto('/');
  await page.locator('#new').click();
  await page.getByRole('button', { name: 'Next', exact: true }).click();
  await page.locator('#body').fill('Private unsaved content');
  await page.route('**/v1/template-preview', route => route.fulfill({ status: 401 }));
  await page.getByRole('button', { name: 'Next', exact: true }).click();
  await page.getByRole('button', { name: 'Next', exact: true }).click();
  await page.locator('#validate').click();
  await expect(page.getByRole('button', { name: 'Continue with Sankrav Account' })).toBeVisible();
  await expect(page.getByText(/session expired/)).toBeVisible();
  await expect(page.locator('#preview')).toHaveCount(0);
  await expect(page.getByText('Private unsaved content')).toHaveCount(0);
});

test('browser refresh preserves the active section and back returns to previous section', async ({ page }) => {
  await page.route('**/v1/applications/*/budget', route => route.fulfill({
    json: { period: null, nextReset: null, pricingUnavailable: 0, rates: [], oldestReservations: [] },
  }));
  await page.route('**/v1/statements', route => route.fulfill({ json: [] }));
  await page.goto('/templates');
  await navigate(page, 'Overview');
  await expect(page).toHaveURL('/overview');
  await expect(page.getByRole('heading', { name: 'Overview' })).toBeVisible();
  await page.reload();
  await expect(page).toHaveURL('/overview');
  await expect(page.getByRole('heading', { name: 'Overview' })).toBeVisible();
  await navigate(page, 'Budgets and reconciliation');
  await expect(page).toHaveURL('/budgets');
  await page.reload();
  await expect(page.getByRole('heading', { name: 'Budgets and reconciliation' })).toBeVisible();
  await page.goBack();
  await expect(page).toHaveURL('/overview');
  await expect(page.getByRole('heading', { name: 'Overview' })).toBeVisible();
});
