import { expect, session, test } from './fixtures';

test('a late Admin team reply cannot render after a role change on the same session', async ({ page }) => {
  let release = () => { /* replaced when the request starts */ };
  const delayed = new Promise<void>(resolve => {
    release = resolve;
  });
  let role = 'Admin';
  await page.route('**/v1/session', route => route.fulfill({ json: { ...session, role } }));
  await page.route('**/v1/team', async route => {
    await delayed;
    await route.fulfill({ json: { items: [{ alias: 'forbidden-name', role: 'Admin' }], issuanceEnabled: true } });
  });
  const waiting = page.waitForRequest('**/v1/team');
  await page.goto('/people');
  await waiting;
  role = 'TemplateManager';
  await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange')));
  await expect(page.getByRole('heading', { name: 'Access restricted' })).toBeVisible();
  release();
  await page.getByRole('button', { name: 'Return to Templates' }).click();
  await expect(page.locator('#new')).toBeVisible();
  await expect(page.locator('body')).not.toContainText('forbidden-name');
  await expect(page.locator('#import')).toHaveCount(0);
});

test('new membership version on the same account destroys an unsaved private draft', async ({ page }) => {
  await page.goto('/templates');
  await page.locator('#new').click();
  await page.locator('#name').fill('stale draft');
  await page.route('**/v1/session', route => route.fulfill({ json: { ...session, accessVersion: 3 } }));
  await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange')));
  await expect(page.locator('#new')).toBeVisible();
  await expect(page.locator('#name')).toHaveCount(0);
  await page.locator('#new').click();
  await expect(page.locator('#name')).toHaveValue('');
});

test('a manager cannot open delivery history by dispatching the timeline event', async ({ page }) => {
  await page.route('**/v1/session', route => route.fulfill({ json: { ...session, role: 'TemplateManager' } }));
  await page.goto('/templates');
  await expect(page.locator('#new')).toBeVisible();
  await page.locator('mb-templates').evaluate(el => el.dispatchEvent(new CustomEvent('timeline', { bubbles: true, detail: 'fake' })));
  await expect(page.getByRole('heading', { name: 'Access restricted' })).toBeVisible();
  await expect(page.locator('mb-delivery')).toHaveCount(0);
});

test('summary paging carries the original filters and a fresh search resets the cursor', async ({ page }) => {
  const queries: string[] = [];
  await page.route('**/v1/session', route => route.fulfill({ json: { ...session, role: 'TemplateManager' } }));
  await page.route('**/v1/summaries/usage*', route => {
    const url = new URL(route.request().url());
    queries.push(url.search);
    return route.fulfill({ json: { rows: [], next: url.searchParams.has('cursor') ? null : 'opaque' } });
  });
  await page.goto('/usage');
  await page.getByLabel('Application', { exact: true }).fill('retail');
  await page.getByLabel('Delivery state').selectOption('Sent');
  await page.getByRole('button', { name: 'Refresh' }).click();
  await page.getByRole('button', { name: 'Next' }).click();
  await expect(page.getByText('Page 2')).toBeVisible();
  await page.getByRole('button', { name: 'Clear filters' }).click();
  await expect(page.getByText('No results for these filters.')).toBeVisible();
  expect(queries).toEqual(['', '?application=retail&status=Sent', '?application=retail&status=Sent&cursor=opaque', '']);
});
