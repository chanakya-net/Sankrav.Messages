import { expect, id, path, revision, session, test } from './fixtures';

test('approved revisions show a compact read-only summary with full configuration on demand', async ({ page }, info) => {
  await page.addInitScript(() => localStorage.setItem('sankrav.theme.v1', 'dark'));
  await page.route('**/v1/session', route => route.fulfill({ json: {
    ...session, simulation: false, scope: 'metatest:MetaTest:12345', testRecipient: '••••0123',
  } }));
  const draft = { ...revision.draft, name: 'Service confirmation', purpose: 'Confirm a service booking',
    body: 'Your booking {{reference}} at {{workshop}} is confirmed. Please arrive ten minutes early.',
    bodyFields: [{ name: 'reference', type: 'Text', limit: 64, example: 'JOB-123' },
      { name: 'workshop', type: 'Text', limit: 64, example: 'Example Garage' }], proposed: ['metatest'] };
  await page.route('**' + path, route => route.fulfill({ json: {
    revision: { ...revision, draft, providerName: 'mb_' + 'a'.repeat(80) }, operation: null, issues: [],
  } }));
  await page.goto('/templates?revision=' + id);
  await expect(page.locator('#review')).toContainText('Provider category · UTILITY');
  await expect(page.locator('.revision-summary')).toContainText('JOB-123');
  await expect(page.locator('.revision-summary')).toContainText('metatest');
  await expect(page.locator('#body')).toBeHidden();
  await expect(page.locator('#preview')).toContainText('Example Garage');
  await page.evaluate(async () => {
    await document.fonts.ready;
  });
  if (process.env['MB_APP_PREVIEW']) {
    await page.screenshot({ path: '.ui-audit/template-' + info.project.name + '.png', fullPage: true, scale: 'css' });
  }
  await page.getByText('Provider details', { exact: true }).click();
  await page.getByRole('button', { name: 'View full configuration' }).click();
  await expect(page.locator('#body')).toBeVisible();
  await expect(page.locator('#body')).toBeDisabled();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
  await page.getByRole('button', { name: 'Hide configuration' }).click();
  await expect(page.locator('#body')).toBeHidden();
});

for (const operation of [null, { kind: 'Sync', state: 'Done', error: 'Refresh failed', created: revision.observed }]) {
  test('refresh cooldown appears once ' + (operation ? 'after a sync error' : 'without an operation'), async ({ page }) => {
    const nextSync = new Date(Date.now() + 60000).toISOString();
    await page.route('**' + path, route => route.fulfill({ json: {
      revision: { ...revision, nextSync }, operation, issues: [],
    } }));
    await page.goto('/templates?revision=' + id);
    await expect(page.locator('#sync')).toBeDisabled();
    await expect(page.locator('#review').getByText(/Next refresh/)).toHaveCount(1);
    if (operation) await expect(page.locator('#review')).toContainText(operation.error);
  });
}

test('a provider category mismatch has a visible warning and blocks publication', async ({ page }) => {
  await page.route('**' + path, route => route.fulfill({ json: {
    revision: { ...revision, category: 'MARKETING' }, operation: null, issues: [],
  } }));
  await page.goto('/templates?revision=' + id);
  await expect(page.locator('#review .pill.warn')).toContainText('Provider category · MARKETING (differs from template)');
  await expect(page.locator('#publish')).toBeDisabled();
});
