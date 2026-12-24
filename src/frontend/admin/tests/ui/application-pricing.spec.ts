import { expect, metaRates, navigate, test } from './fixtures';

const credential = { version: 1, ready: new Date().toISOString(), revoked: false };
const app = (applicationId: string, pricing: object | null) => ({
  applicationId, displayName: applicationId, purpose: 'Updates', enabled: true, credentialVersion: 1, credential, tenants: [],
  settingsVersion: 1, pricing,
});
const balance = {
  id: 'dec', app: 'priced', start: '2026-12-01T00:00:00Z', end: '2027-01-01T00:00:00Z', limit: 100, available: 100, settled: 0,
  held: 0, version: 1, paused: false, freeze: null, threshold: 0, renewal: 100,
};
const registry = {
  products: [app('priced', { utilityPrice: 0.2, authenticationPrice: 0.1357, marketingPrice: 1.0185 }), app('unpriced', null)],
  configured: [], grants: [], balances: [balance], periods: [balance], freezes: [], asOf: new Date().toISOString(),
};

test('a new application starts at the minimum prices and refuses lower ones', async ({ page }) => {
  const sent: Record<string, unknown>[] = [];
  await page.route('**/v1/applications/order-service/create', route => {
    sent.push(route.request().postDataJSON());
    return route.fulfill({ json: {
      app: 'order-service', environment: 'local', brokerUser: 'demo', version: 1,
      brokerPassword: 'example', manifestToken: 'example', controlToken: 'example', encryptionKey: 'synthetic',
    } });
  });
  await page.goto('/applications');
  await page.getByRole('button', { name: 'New application' }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByLabel('Utility price')).toHaveValue('0.1357');
  await expect(dialog.getByLabel('OTP price')).toHaveValue('0.1357');
  await expect(dialog.getByLabel('Marketing price')).toHaveValue('1.0185');
  await dialog.getByLabel('Display name').fill('Order Service');
  await dialog.getByLabel('Audit reason').fill('Connect orders');
  await dialog.getByLabel('Monthly balance in INR').fill('1000');
  await expect(dialog.getByText('No margin at this price.')).toHaveCount(3);
  await dialog.getByLabel('Utility price').fill('abc');
  await expect(dialog.getByText('use a number below 10,000')).toBeVisible();
  await dialog.getByLabel('Utility price').fill('0.1');
  await expect(dialog.getByText('Utility price cannot be below ₹0.1357')).toBeVisible();
  await dialog.getByRole('button', { name: 'Create application' }).click();
  expect(sent).toHaveLength(0);
  await dialog.getByLabel('Utility price').fill('0.2');
  await expect(dialog.getByText('Your margin ₹0.0643')).toBeVisible();
  await expect(dialog.getByText('about 5,000 utility messages')).toBeVisible();
  await dialog.getByRole('button', { name: 'Create application' }).click();
  await expect(dialog.getByLabel('Encryption key')).toHaveValue('synthetic');
  expect(sent[0]['pricing']).toEqual({ utility: 0.2, authentication: 0.1357, marketing: 1.0185, monthlyBalance: 1000 });
});

test('existing applications can change prices or turn charging on', async ({ page }) => {
  const sent: Record<string, unknown>[] = [];
  await page.route('**/v1/applications', route => route.fulfill({ json: registry }));
  await page.route('**/v1/applications/*/edit', route => {
    sent.push(route.request().postDataJSON());
    return route.fulfill({ status: 204 });
  });
  await page.goto('/applications');
  const dialog = page.getByRole('dialog');
  const save = async () => {
    await dialog.getByLabel('Audit reason').fill('Agreed price');
    await dialog.getByRole('button', { name: 'Save' }).click();
    await expect(dialog).toBeHidden();
  };
  const settings = page.getByRole('button', { name: 'Settings', exact: true });
  await page.getByRole('combobox', { name: 'Application' }).selectOption('priced');
  await settings.click();
  await expect(dialog.getByLabel('Utility price')).toHaveValue('0.2');
  await expect(dialog.getByLabel('Monthly balance in INR')).toHaveValue('100');
  await save();
  expect(sent.pop()).not.toHaveProperty('pricing');
  await settings.click();
  await dialog.getByLabel('Utility price').fill('0.25');
  await save();
  expect(sent.pop()?.['pricing']).toEqual({ utility: 0.25, authentication: 0.1357, marketing: 1.0185, monthlyBalance: null });

  await page.getByRole('combobox', { name: 'Application' }).selectOption('unpriced');
  await settings.click();
  await expect(dialog.getByLabel('Utility price')).toHaveCount(0);
  await dialog.getByLabel('Charge this application per message').check();
  await dialog.getByLabel('Monthly balance in INR').fill('50');
  await save();
  expect(sent.pop()?.['pricing']).toEqual({ utility: 0.1357, authentication: 0.1357, marketing: 1.0185, monthlyBalance: 50 });
});

test('an application without a renewing balance can still change its prices or start one', async ({ page }) => {
  const sent: Record<string, unknown>[] = [];
  await page.route('**/v1/applications', route => route.fulfill({
    json: { ...registry, balances: [], periods: [{ ...balance, renewal: null }] },
  }));
  await page.route('**/v1/applications/*/edit', route => {
    sent.push(route.request().postDataJSON());
    return route.fulfill({ status: 204 });
  });
  await page.goto('/applications');
  const dialog = page.getByRole('dialog');
  for (const [label, value] of [['Utility price', '0.25'], ['Monthly balance in INR', '100']]) {
    await page.getByRole('button', { name: 'Settings', exact: true }).click();
    await expect(dialog.getByLabel('Monthly balance in INR')).toHaveValue('');
    await dialog.getByLabel(label).fill(value);
    await dialog.getByLabel('Audit reason').fill('Agreed price');
    await dialog.getByRole('button', { name: 'Save' }).click();
    await expect(dialog).toBeHidden();
  }
  expect(sent.map(body => body['pricing'])).toEqual([
    { utility: 0.25, authentication: 0.1357, marketing: 1.0185, monthlyBalance: null },
    { utility: 0.2, authentication: 0.1357, marketing: 1.0185, monthlyBalance: 100 },
  ]);
});

test('administrators record a new Meta rate after confirming it', async ({ page }) => {
  const sent: unknown[] = [];
  await page.route('**/v1/meta-rates', route => {
    if (route.request().method() === 'GET') return route.fulfill({ json: metaRates });
    sent.push(route.request().postDataJSON());
    return route.fulfill({ status: 204 });
  });
  await page.goto('/overview');
  await navigate(page, 'Meta rates');
  await expect(page.getByRole('heading', { name: 'Meta rates' })).toBeVisible();
  await expect(page.getByRole('cell', { name: '₹1.0185' })).toBeVisible();
  await page.getByLabel('Meta rate before GST (INR)').fill('0.13');
  await page.getByLabel('Starts on (Asia/Kolkata)').fill('2027-01-01');
  await page.getByLabel('Audit reason').fill('January rate card');
  await page.getByRole('button', { name: 'Review rate' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Record rate' }).click();
  await expect(page.getByText('Meta rate recorded.')).toBeVisible();
  await expect(page.getByLabel('Starts on (Asia/Kolkata)')).not.toHaveValue('');
  await expect(page.getByLabel('Meta rate before GST (INR)')).toHaveValue('');
  expect(sent).toEqual([{ category: 'Utility', price: 0.13, taxPercent: 18, start: '2027-01-01', reason: 'January rate card' }]);
});
