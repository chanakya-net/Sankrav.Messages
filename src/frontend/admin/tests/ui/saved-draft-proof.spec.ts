import type { Route } from '@playwright/test';
import { expect, id, path, revision, test } from './fixtures';

test('older MFA permits reading template details and still protects history', async ({ page }) => {
  const targets: string[] = [];
  await page.route('**/v1/session/proofs', route => {
    targets.push(route.request().postDataJSON().target);
    return route.fulfill({ status: 409, json: { error: 'ReauthenticationRequired' } });
  });
  await page.goto('/templates');
  await page.locator('[data-id]').click();
  await expect(page.locator('#revision')).toBeVisible();
  expect(targets).toEqual([]);
  await page.getByRole('button', { name: 'View history' }).click();
  await expect(page.getByRole('button', { name: 'Verify with Sankrav Account' })).toBeVisible();
  expect(targets).toEqual([path + '/history']);
});

for (const mode of ['new', 'copy', 'edit'] as const) {
  test(`a committed ${mode} draft exits editing if the online check requires verification after saving`, async ({ page }) => {
    let writes = 0;
    const detail = { revision: { ...revision, status: 'Draft' }, issues: [], operation: null };
    const write = (route: Route) => {
      if (route.request().method() === 'POST' || route.request().method() === 'PUT') {
        writes++;
        return route.fulfill({ json: { id } });
      }
      return route.fallback();
    };
    await page.route('**/v1/templates', write);
    await page.route('**/v1/templates/receipt/revisions', write);
    await page.route('**' + path, route => {
      if (route.request().method() === 'PUT') return write(route);
      if (writes > 0) return route.fulfill({ status: 409, json: { error: 'ReauthenticationRequired' } });
      return route.fulfill({ json: detail });
    });
    await page.goto(mode === 'new' ? '/templates' : '/templates?revision=' + id);
    if (mode === 'new') {
      await page.locator('#new').click();
      const next = page.getByRole('button', { name: 'Next', exact: true });
      await page.locator('#key').fill('new_receipt');
      await page.locator('#name').fill('New receipt');
      await page.locator('#purpose').fill('Synthetic operations');
      await next.click();
      await page.locator('#body').fill('Synthetic receipt');
      await next.click();
      await next.click();
    } else if (mode === 'copy') {
      await page.locator('#copy').click();
      await page.locator('#body').fill('Corrected receipt');
    } else {
      await page.locator('#body').fill('Edited receipt');
    }
    await page.locator('#save').click();
    await expect(page.getByText('Draft saved. Verify to reopen it.')).toBeVisible();
    await expect(page.getByRole('heading', { name: 'Templates' })).toBeVisible();
    await expect(page.locator('#save')).toHaveCount(0);
    await expect(page.getByRole('button', { name: 'Verify with Sankrav Account' })).toBeVisible();
    expect(writes).toBe(1);
  });
}
