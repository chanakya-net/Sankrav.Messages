import { expect, test } from './fixtures';

test('issue an application credential once and change access without registering a merchant', async ({ page }, info) => {
  let version = 0;
  let revoked = false;
  const existing = { applicationId: 'existing', enabled: true, tenants: [] };
  await page.route('**/v1/applications', route => route.fulfill({ json: {
    products: version ? [existing, {
      applicationId: 'order-service', displayName: 'Order Service', enabled: !revoked,
      credentialVersion: version, credential: { version, ready: new Date().toISOString(), revoked }, tenants: [],
    }] : [existing],
    configured: [], grants: [], balances: [], periods: [], freezes: [], asOf: new Date().toISOString(),
  } }));
  await page.route('**/v1/applications/order-service/*', route => {
    const operation = route.request().url().split('/').pop();
    const data = route.request().postDataJSON();
    expect(data.version).toBe(version);
    expect(data).not.toHaveProperty('tenants');
    if (operation === 'revoke') {
      revoked = true;
      return route.fulfill({ status: 204 });
    }
    version++;
    return route.fulfill({ json: {
      app: 'order-service', environment: 'local', brokerUser: 'demo', version,
      brokerPassword: 'example', manifestToken: 'example', controlToken: 'example', encryptionKey: 'synthetic-' + version,
    } });
  });
  await page.goto('/applications');
  await page.getByLabel('Access reason').fill('   ');
  await page.getByRole('button', { name: 'Disable product' }).click();
  await expect(page.locator('#access-reason-error')).toBeVisible();
  await page.getByRole('button', { name: 'New application' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByLabel('Display name').fill('Order Service');
  await expect(dialog.getByLabel('Application ID')).toHaveValue('order-service');
  if (process.env['MB_APP_EVIDENCE']) await page.screenshot({ path: process.env['MB_APP_EVIDENCE'] + '/' + info.project.name + '.png' });
  await dialog.getByLabel('Monthly balance in INR').fill('1000');
  await dialog.getByLabel('Audit reason').fill('Connect order updates');
  await dialog.getByRole('button', { name: 'Create application' }).click();
  await expect(dialog.getByLabel('Encryption key')).toHaveValue('synthetic-1');
  await dialog.getByRole('button', { name: /saved these credentials/ }).click();
  await expect(page.getByLabel('Encryption key')).toHaveCount(0);
  await expect(page.getByRole('combobox', { name: 'Application' })).toHaveValue('order-service');
  await expect(page.getByLabel('Access reason')).toHaveValue('');
  await expect(page.locator('#access-reason-error')).toHaveCount(0);
  await page.getByRole('button', { name: 'Rotate credentials' }).click();
  await dialog.getByLabel('Audit reason').fill('Test rotation');
  await dialog.getByRole('button', { name: 'Rotate credentials' }).click();
  await expect(dialog.getByLabel('Encryption key')).toHaveValue('synthetic-2');
  await dialog.getByRole('button', { name: /saved these credentials/ }).click();
  await page.getByRole('button', { name: 'Revoke credentials' }).click();
  await dialog.getByLabel('Audit reason').fill('End test');
  await dialog.getByRole('button', { name: 'Revoke credentials' }).click();
  await expect(page.getByText('Revoked', { exact: true })).toBeVisible();
});
