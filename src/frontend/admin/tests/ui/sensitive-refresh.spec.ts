import { expect, id, path, revision, test } from './fixtures';

test('finance timer refreshes the registry only and does not interrupt typing with stale MFA', async ({ page }) => {
  let proofs = 0;
  let expired = false;
  await page.route('**/v1/session/proofs', route => {
    proofs++;
    return route.fulfill(expired
      ? { status: 409, json: { error: 'ReauthenticationRequired' } }
      : { json: { grant: 'synthetic-proof', expires: 'later' } });
  });
  await page.route('**/v1/applications/*/budget', route => route.fulfill({
    json: { period: null, nextReset: null, pricingUnavailable: 0, rates: [], oldestReservations: [] },
  }));
  await page.route('**/v1/statements', route => route.fulfill({ json: [] }));
  await page.clock.install();
  await page.goto('/budgets');
  await expect(page.getByRole('heading', { name: 'Full-period funds (INR)' })).toBeVisible();
  const reason = page.locator('[name=reason]').first();
  await reason.fill('Unsaved adjustment');
  await reason.focus();
  const before = proofs;
  expired = true;
  await page.clock.fastForward(41000);
  await expect(page.getByText(/Protected financial details may be out of date/)).toBeVisible();
  await expect(reason).toBeFocused();
  await expect(reason).toHaveValue('Unsaved adjustment');
  expect(proofs).toBe(before);
  await page.getByRole('button', { name: 'Refresh balances' }).click();
  await expect(page.getByRole('button', { name: 'Verify with Sankrav Account' })).toBeVisible();
  expect(proofs).toBeGreaterThan(before);
});

test('audit stays stable until manually refreshed', async ({ page }) => {
  let proofs = 0;
  let expired = false;
  await page.route('**/v1/session/proofs', route => {
    proofs++;
    return route.fulfill(expired
      ? { status: 409, json: { error: 'ReauthenticationRequired' } }
      : { json: { grant: 'synthetic-proof', expires: 'later' } });
  });
  await page.route('**/v1/deliveries?*', route => route.fulfill({
    json: { rows: [], incidents: [], issues: [], asOf: revision.observed, more: false },
  }));
  await page.clock.install();
  await page.goto('/exceptions');
  await page.getByText('Operator audit, consent and template alerts').click();
  await expect(page.getByRole('heading', { name: 'Consent activity' })).toBeVisible();
  const refresh = page.getByRole('button', { name: 'Refresh audit' });
  await refresh.focus();
  const before = proofs;
  expired = true;
  await page.clock.fastForward(41000);
  await expect(page.getByText('Audit data may be out of date.')).toBeVisible();
  await expect(refresh).toBeFocused();
  expect(proofs).toBe(before);
  await refresh.click();
  await expect(page.getByRole('button', { name: 'Verify with Sankrav Account' })).toBeVisible();
});

test('provider operation polling obtains status only, never new protected detail proofs', async ({ page }) => {
  const operation = { id, state: 'Queued', kind: 'Create', created: revision.observed, due: revision.observed, error: null };
  await page.route('**' + path, route => route.fulfill({
    json: { revision: { ...revision, status: 'Submitting' }, issues: [], operation },
  }));
  let proofs = 0;
  await page.route('**/v1/session/proofs', route => {
    proofs++;
    return route.fulfill({ json: { grant: 'synthetic-proof', expires: 'later' } });
  });
  await page.route('**/v1/template-operations/*', route => route.fulfill({ json: { ...operation, state: 'Done' } }));
  await page.clock.install();
  await page.goto('/templates?revision=' + id);
  await expect(page.locator('#review')).toBeVisible();
  const before = proofs;
  await page.clock.fastForward(5000);
  await expect(page.getByRole('button', { name: 'Refresh review details' })).toBeVisible();
  expect(proofs).toBe(before);
});

test('delivery detail timer shows stale evidence without preparing another protected read', async ({ page }) => {
  const createdAt = revision.observed;
  const row = { id, applicationId: 'retail', tenantId: 'market', templateRevision: 'invoice:1',
    messageId: 'invoice-17', createdAt, state: 'Delivered', processing: 'Completed', attempts: 1 };
  const detail = { ...row, locale: 'en-US', policy: 'Simulated', expiresAt: createdAt, callbacks: true,
    projected: true, attempts: [], facts: [], audit: [] };
  let proofs = 0;
  await page.route('**/v1/session/proofs', route => {
    proofs++;
    return route.fulfill({ json: { grant: 'synthetic-proof', expires: 'later' } });
  });
  await page.route('**/v1/deliveries?*', route => route.fulfill({
    json: { rows: [row], issues: [], asOf: createdAt, more: false },
  }));
  await page.route('**/v1/deliveries/' + id, route => route.fulfill({ json: detail }));
  await page.clock.install();
  await page.goto('/exceptions');
  await page.getByRole('button', { name: 'View timeline' }).click();
  const refresh = page.getByRole('button', { name: 'Refresh timeline' });
  await expect(refresh).toBeVisible();
  await page.clock.runFor(100);
  await expect(page.locator('#delivery-heading')).toBeFocused();
  await refresh.focus();
  await expect(refresh).toBeFocused();
  const before = proofs;
  await page.clock.fastForward(46000);
  await expect(page.getByText(/Data may be out of date/)).toBeVisible();
  expect(proofs).toBe(before);
  await expect(refresh).toBeFocused();
});

test('a confirmed financial write still refreshes sensitive balances explicitly', async ({ page }) => {
  let reads = 0;
  let committed = false;
  const allocation = {
    app: 'garage', id, start: revision.observed, end: '2027-01-01T00:00:00Z',
    version: 1, paused: false, freeze: null, limit: '0.230', available: '0.230', held: '0',
    settled: '0', threshold: 80, renewal: '0.230',
  };
  await page.route('**/v1/applications/*/budget', route => {
    if (route.request().method() === 'PUT') {
      if (!route.request().postDataJSON().preview) committed = true;
      return route.fulfill({ json: allocation });
    }
    reads++;
    return route.fulfill({ json: {
      period: committed ? allocation : null, nextReset: null, pricingUnavailable: 0, rates: [], oldestReservations: [],
    } });
  });
  await page.route('**/v1/applications/*/ledger?*', route => route.fulfill({ json: { entries: [], next: null } }));
  await page.route('**/v1/statements', route => route.fulfill({ json: [] }));
  await page.goto('/budgets');
  await expect(page.getByRole('heading', {name:'Full-period funds (INR)'})).toBeVisible();
  const before = reads;
  await page.getByLabel('Amount in INR').fill('0.230');
  await page.locator('[name=reason]').fill('Synthetic allocation');
  await page.getByRole('button', { name: 'Preview change' }).click();
  await page.getByRole('dialog').getByText('Save change', { exact: true }).click();
  await expect(page.getByText(/Saved · garage/)).toBeVisible();
  await expect.poll(() => reads).toBeGreaterThan(before);
  expect(committed).toBe(true);
});
