import { expect, id, path, revision, session, test } from './fixtures';
import type { Page } from '@playwright/test';

const meta = { ...session, simulation: false, scope: 'metatest:MetaTest:12345', testRecipient: '••••0123' };
const send = (page: Page) => page.getByRole('button', { name: 'Send Test Message', exact: true });

async function configure(page: Page, published = false): Promise<void> {
  await page.route('**/v1/session', route => route.fulfill({ json: meta }));
  const rows = [{ applicationId: 'metatest', grant: published ? { current: id } : null, waiting: 0 }];
  await page.route('**' + path + '/impact', route => route.fulfill({ json: { rows, usage: [] } }));
}

test('simulation has no real test send action', async ({ page }) => {
  await page.goto('/templates');
  await expect(page.locator('#new')).toBeVisible();
  await expect(send(page)).toHaveCount(0);
  await page.locator('[data-id]').click();
  await expect(page.locator('#preview')).toBeVisible();
  await expect(send(page)).toHaveCount(0);
});

test('greeting requires confirmation, posts once and checks status without resending', async ({ page }) => {
  await configure(page);
  const posted: unknown[] = [];
  await page.route('**/v1/test-messages', route => {
    const body = route.request().postDataJSON();
    posted.push(body);
    expect(route.request().headers()['x-csrf']).toBe(session.csrf);
    return route.fulfill({ status: 202, json: { requestId: body.requestId, state: 'Queued' } });
  });
  await page.route('**/v1/test-messages/*', route => route.fulfill({ json: { requestId: id, state: 'Accepted' } }));
  await page.goto('/templates');
  await send(page).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog).toContainText('••••0123');
  await expect(dialog).toContainText('hello_world');
  await dialog.getByText('Cancel').click();
  expect(posted).toHaveLength(0);
  await send(page).click();
  await dialog.getByText('Send once').click();
  await expect(page.getByText(/RabbitMQ confirmed/)).toBeVisible();
  await page.getByRole('button', { name: 'Check status' }).click();
  await expect(page.getByText(/Confirm delivery/)).toBeVisible();
  expect(posted).toEqual([{ requestId: expect.any(String), template: 'hello_world', revision: null, version: 0, confirmed: true }]);
});

test('unpublished or stale utility revisions cannot send', async ({ page }) => {
  await configure(page);
  await page.goto('/templates?revision=' + id);
  await expect(send(page)).toBeDisabled();
  await expect(page.getByText(/Publish this revision/)).toBeVisible();
  await configure(page, true);
  const stale = { ...revision, observed: '2020-01-01T00:00:00Z' };
  await page.route('**' + path, route => route.fulfill({ json: { revision: stale, issues: [], operation: null } }));
  await page.reload();
  await expect(page.getByText(/Refresh approval/)).toBeVisible();
  await expect(send(page)).toBeDisabled();
});

test('published utility sends only the pinned identity and reports an uncertain outcome', async ({ page }) => {
  await configure(page, true);
  await page.route('**/v1/test-messages', route => route.fulfill({ status: 503 }));
  await page.goto('/templates?revision=' + id);
  await send(page).click();
  await expect(page.getByRole('dialog')).toContainText('receipt · en-IN · Text · v2');
  const pending = page.waitForRequest('**/v1/test-messages');
  await page.getByText('Send once').click();
  expect((await pending).postDataJSON()).toEqual({
    requestId: expect.any(String), template: 'utility', revision: id, version: revision.version, confirmed: true,
  });
  await expect(page.getByText(/Outcome unknown/)).toBeVisible();
  await expect(page.getByRole('button', { name: 'Check status' })).toBeVisible();
});
