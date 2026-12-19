import { catalog, expect, id, session, test } from './fixtures';

test('sign-in failure preserves the account and retry loads the catalog', async ({ page }) => {
  await page.route('**/v1/session', route => route.fulfill({ status: 401 }), { times: 1 });
  await page.route('**/auth/sign-in', route => route.fulfill({ status: 200 }));
  await page.route('**/auth/sign-in', route => route.fulfill({ status: 401, json: { error: 'Invalid credentials' } }), { times: 1 });
  await page.goto('/sign-in');
  await page.getByLabel('Account').fill(session.login);
  await page.getByLabel('Password').fill('synthetic password');
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByRole('alert')).toContainText('Invalid credentials');
  await expect(page.getByLabel('Account')).toHaveValue(session.login);
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByRole('heading', { name: 'Templates' })).toBeVisible();
});

test('filter, page, deep-link and return with focus restored', async ({ page }) => {
  await page.route('**/v1/templates?*', route => route.fulfill({ json: { ...catalog, more: true } }));
  await page.goto('/templates?locale=en-IN');
  await page.locator('[name=search]').fill('Receipt');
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
  await expect(page.getByLabel('Account')).toBeVisible();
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
  await page.getByRole('button', { name: 'Overview', exact: true }).click();
  await expect(page).toHaveURL('/overview');
  await expect(page.getByRole('heading', { name: 'Overview' })).toBeVisible();
  await page.reload();
  await expect(page).toHaveURL('/overview');
  await expect(page.getByRole('heading', { name: 'Overview' })).toBeVisible();
  await page.getByRole('button', { name: 'Budgets and reconciliation', exact: true }).click();
  await expect(page).toHaveURL('/budgets');
  await page.reload();
  await expect(page.getByRole('heading', { name: 'Budgets and reconciliation' })).toBeVisible();
  await page.goBack();
  await expect(page).toHaveURL('/overview');
  await expect(page.getByRole('heading', { name: 'Overview' })).toBeVisible();
});
