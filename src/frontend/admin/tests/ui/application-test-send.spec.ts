import { catalog, expect, id, path, revision, session, test } from './fixtures';
import type { Page } from '@playwright/test';

const app = 'sankrav-garage';
const send = (page: Page) => page.getByRole('button', { name: 'Send Test Message', exact: true });

async function setup(page: Page, apps = [app]) {
  const meta = { ...session, simulation: false, scope: 'metatest:MetaTest:12345', testRecipient: '••••0123' };
  const rows = apps.map(applicationId => ({ applicationId, enabled: true, waiting: 0, grant: { current: id } }));
  rows.push({ applicationId: 'disabled', enabled: false, waiting: 0, grant: { current: id } });
  const active = Object.fromEntries(apps.map(name => [name, revision.number]));
  await page.route('**/v1/session', route => route.fulfill({ json: meta }));
  await page.route('**' + path + '/impact', route => route.fulfill({ json: { rows, usage: [] } }));
  await page.route('**/v1/templates?*', route => route.fulfill({ json: {
    more: false, apps, rows: [{ ...catalog.rows[0], active }],
  } }));
}

test('the template page uses its only enabled grant and sends the confirmed application ID', async ({ page }) => {
  await setup(page);
  const sent: unknown[] = [];
  await page.route('**/v1/test-messages', route => {
    sent.push(route.request().postDataJSON());
    return route.fulfill({ status: 202, json: { requestId: id, state: 'Queued' } });
  });
  await page.goto('/templates?revision=' + id);
  await send(page).click();
  await expect(page.getByRole('dialog')).toContainText(app);
  expect(sent).toHaveLength(0);
  await page.getByText('Send once').click();
  await expect(page.getByText(/RabbitMQ confirmed/)).toBeVisible();
  expect(sent).toEqual([{ requestId: expect.any(String), applicationId: app, template: 'utility',
    revision: id, version: revision.version, confirmed: true }]);
});

test('catalog shortcut opens the granted application and template without sending', async ({ page }) => {
  await setup(page);
  await page.goto('/templates');
  await page.getByRole('button', { name: 'Test Receipt' }).click();
  await expect(page.getByRole('combobox', { name: 'Application', exact: true })).toHaveValue(app);
  await expect(page.getByRole('combobox', { name: 'Template', exact: true })).toHaveValue(id);
  await expect(send(page)).toBeEnabled();
});

test('multiple grants require a choice on the template page and shortcut', async ({ page }) => {
  await setup(page, [app, 'metatest']);
  await page.goto('/templates?revision=' + id);
  await expect(send(page)).toBeDisabled();
  await page.getByLabel('Test application').selectOption(app);
  await expect(send(page)).toBeEnabled();
  await page.goto('/templates');
  await page.getByRole('button', { name: 'Test Receipt' }).click();
  const picker = page.getByRole('combobox', { name: 'Application', exact: true });
  await expect(picker).toHaveValue('');
  await expect(send(page)).toHaveCount(0);
  await picker.selectOption(app);
  await expect(page.getByRole('combobox', { name: 'Template', exact: true })).toHaveValue(id);
  await expect(send(page)).toBeEnabled();
});
