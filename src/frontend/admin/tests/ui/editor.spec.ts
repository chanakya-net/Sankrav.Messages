import { expect, id, path, revision, test } from './fixtures';

test('preview variables and buttons, switch media, discard without horizontal overflow', async ({ page }) => {
  await page.goto('/templates');
  await page.locator('#new').click();
  await page.locator('#header').fill('Hello {{merchant}}');
  await page.locator('#headerFields [name=example]').fill('Merchant');
  await page.locator('#body').fill('Received ');
  await page.locator('#insert').click();
  await page.locator('#bodyFields [name=example]').fill('₹150');
  await page.locator('#add').click();
  await page.locator('[name=label]').fill('Receipt');
  const bubble = page.locator('.bubble');
  await expect(bubble).toContainText('Hello Merchant');
  await expect(bubble).toContainText('Received ₹150');
  await expect(bubble).toContainText('Receipt');
  await page.getByText('Remove', { exact: true }).click();
  await expect(bubble).not.toContainText('Receipt');
  await page.locator('#variant').selectOption('Attachment');
  await page.locator('#sample').setInputFiles({ name: 'demo.pdf', mimeType: 'application/pdf', buffer: Buffer.from('sample') });
  await expect(bubble).toContainText('demo.pdf');
  await page.locator('#variant').selectOption('Image');
  await expect(bubble).not.toContainText('demo.pdf');
  await expect(page.locator('#header')).toHaveCount(0);
  await page.getByRole('button', { name: 'Jump to preview ↓' }).click();
  await expect(page.locator('#preview')).toBeFocused();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
  await page.locator('#back').click();
  await page.getByRole('button', { name: 'Discard' }).click();
  await expect(page.locator('#new')).toBeVisible();
});

test('validation links focus fields and a conflict shows both drafts', async ({ page }) => {
  await page.route('**/v1/template-preview', route => route.fulfill({ json: { issues: [{ field: 'body', message: 'Missing text' }] } }));
  await page.route('**/v1/templates', route => route.request().method() === 'POST'
    ? route.fulfill({ status: 409, json: { error: 'Version conflict', details: id } }) : route.fallback());
  await page.goto('/templates');
  await page.locator('#new').click();
  await page.locator('#validate').click();
  await page.getByRole('button', { name: /Missing text/ }).click();
  await expect(page.locator('#body')).toBeFocused();
  await page.locator('#body').fill('Proposed text');
  await page.locator('#save').click();
  await expect(page.locator('details')).toContainText(revision.draft.body);
  await expect(page.locator('details')).toContainText('Proposed text');
  await page.getByText('Discard edits and open saved version').click();
  await expect(page.locator('#body')).toHaveValue(revision.draft.body);
});

test('mapping an existing provider template keeps variables and posts its identity', async ({ page }) => {
  const provider = {
    id: 'provider-receipt', name: 'sample_receipt', language: 'en_IN', format: 'NAMED',
    components: [{ type: 'BODY', text: 'Paid {{amount}}' }],
  };
  await page.route('**/v1/provider-templates?*', route => route.fulfill({ json: [provider] }));
  await page.route('**/v1/template-imports', route => route.fulfill({ json: { id } }));
  await page.goto('/');
  await page.locator('#import').click();
  await page.getByLabel('Provider name').fill(provider.name);
  await page.getByText('Search inventory').click();
  await page.locator('[data-pick]').click();
  await page.locator('#bodyFields [name=example]').fill('₹20');
  await expect(page.locator('.bubble')).toContainText('Paid ₹20');
  const request = page.waitForRequest('**/v1/template-imports');
  await page.getByText('Import mapping').click();
  expect((await request).postDataJSON()).toMatchObject({ id: provider.id, name: provider.name, draft: { locale: 'en-IN' } });
  await expect(page.getByText(/Mapping imported/)).toBeVisible();
});

test('a saved draft requires confirmation and sends its version for review', async ({ page }) => {
  const data = { revision: { ...revision, status: 'Draft' }, issues: [], operation: null };
  await page.route('**' + path, route => route.fulfill({ json: data }), { times: 1 });
  await page.route('**' + path + '/submit', route => route.fulfill({ status: 202 }));
  await page.goto('/templates?revision=' + id);
  await page.locator('#submit').click();
  await expect(page.getByRole('dialog')).toContainText('local simulation');
  await page.getByRole('button', { name: 'Cancel' }).click();
  await page.locator('#submit').click();
  const request = page.waitForRequest('**' + path + '/submit');
  await page.getByRole('dialog').getByText('Submit', { exact: true }).click();
  expect((await request).postDataJSON()).toEqual({ version: revision.version });
  await expect(page.locator('#publish')).toBeEnabled();
});

test('a dense saved body blocks submission and live feedback clears when corrected', async ({ page }) => {
  const body = 'Sankrav · {{merchant}} job {{job}} is {{status}}. Next step {{action}}.';
  const draft = { ...revision.draft, body };
  const issues = [{ field: 'body', message: 'Too many variables for this body.' }];
  const data = { revision: { ...revision, status: 'Draft', draft }, issues, operation: null };
  await page.route('**' + path, route => route.fulfill({ json: data }));
  await page.goto('/templates?revision=' + id);
  await expect(page.locator('#body-warning')).toContainText('9 fixed words');
  await expect(page.locator('#submit')).toBeDisabled();
  await expect(page.locator('#save')).toBeEnabled();
  await page.locator('#body').fill(body + ' Please contact us with any questions.');
  await expect(page.locator('#body-warning')).toHaveCount(0);
  await expect(page.locator('#submit')).toBeDisabled();
});

test('a historical Meta rejection gives corrective guidance without losing its code', async ({ page }) => {
  const reason = 'Meta refused the request (HTTP 400) code 100 error_subcode 2388293';
  const data = { revision: { ...revision, status: 'Rejected', reason }, issues: [], operation: null };
  await page.route('**' + path, route => route.fulfill({ json: data }));
  await page.goto('/templates?revision=' + id);
  await expect(page.locator('#review')).toContainText('2388293');
  await expect(page.locator('#review')).toContainText('Add fixed words');
  await expect(page.locator('#copy')).toBeEnabled();
});
