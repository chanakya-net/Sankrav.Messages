import { navigate, expect, id, test } from './fixtures';

test('inspect conflicting delivery, preview without sending and return to filtered results', async ({ page }, info) => {
  if (info.project.name === 'mobile') await page.setViewportSize({ width: 320, height: 720 });
  const createdAt = '2026-12-19T10:00:00Z';
  const row = { id, applicationId: 'retail', tenantId: 'market', templateRevision: 'invoice:1', messageId: 'invoice-17',
    createdAt, state: 'Delivered', processing: 'Completed', conflict: true, attempts: 1 };
  const detail = { ...row, locale: 'en-US', policy: 'MetaTest', expiresAt: createdAt, callbacks: true, projected: true,
    attempts: [{ number: 1, startedAt: createdAt, result: 'Accepted' }],
    facts: [{ attempt: 1, kind: 'failed', code: 131026, providerTime: createdAt, received: createdAt },
      { attempt: 1, kind: 'delivered', providerTime: createdAt, received: createdAt }], audit: [] };
  await page.route('**/v1/deliveries?*', route => route.fulfill({ json: { rows: [row], issues: [], asOf: createdAt, more: false } }));
  await page.route('**/v1/deliveries/' + id, route => route.fulfill({ json: detail }));
  await page.route('**/v1/deliveries/*/preview', route => route.fulfill({ json: {
    previewId: id, blocker: 'Review only.', expires: createdAt,
  } }));
  await page.goto('/templates');
  await navigate(page, 'Exceptions and audit');
  await page.getByLabel('Merchant').fill('market');
  await page.getByRole('button', { name: 'Apply filters' }).click();
  const open = page.getByRole('button', { name: 'View timeline' });
  await open.click();
  await expect(page.getByText(/131026/)).toBeVisible();
  await expect(page.getByRole('alert')).toContainText('Conflicting evidence');
  await page.getByRole('button', { name: 'Preview recovery' }).click();
  await expect(page.getByText(/Review only/)).toBeVisible();
  await expect(page.getByLabel('Review reason')).toBeFocused();
  await expect(page.getByText('Record review')).toBeDisabled();
  await expect(page.getByText(/^Provider /).first()).toContainText('UTC');
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBeTruthy();
  await page.getByText('Cancel').click();
  await expect(page.getByText('Preview recovery')).toBeFocused();
  await page.getByText('Back to results', { exact: false }).click();
  await expect(open).toBeFocused();
  await expect(page.getByLabel('Merchant')).toHaveValue('market');
});

test('a stale resend preview cannot be reused and never calls the test-send endpoint', async ({ page }) => {
  const createdAt = '2026-12-19T10:00:00Z';
  const row = { id, applicationId: 'phase1-test', tenantId: 'test-shop', templateRevision: 'hello_world:1',
    messageId: 'receipt-17', createdAt, state: 'Unknown', processing: 'Abandoned', attempts: 1 };
  const detail = { ...row, locale: 'en-US', policy: 'MetaTest', expiresAt: createdAt, callbacks: true,
    projected: true, attempts: [], facts: [], links: [], audit: [] };
  await page.route('**/v1/deliveries?*', route => route.fulfill({ json: { rows: [row], issues: [], asOf: createdAt } }));
  await page.route('**/v1/deliveries/' + id, route => route.fulfill({ json: detail }));
  await page.route('**/v1/deliveries/*/preview', route => route.fulfill({ json: {
    previewId: id, blocker: 'One greeting is eligible.', expires: createdAt, resend: true,
  } }));
  let confirmations = 0;
  await page.route('**/v1/deliveries/*/resend', route => {
    confirmations++;
    expect(route.request().postDataJSON()).toEqual({ previewId: id, reason: 'Requested again', acknowledge: true });
    return route.fulfill({ status: 409, json: { error: 'New delivery evidence. Review again.' } });
  });
  await page.goto('/templates');
  await navigate(page, 'Usage and history');
  await page.getByText('Delivery review and repair', { exact: true }).click();
  await page.getByText('View timeline').click();
  await page.getByText('Preview recovery').click();
  const confirm = page.getByText('Confirm one linked resend');
  await expect(confirm).toBeDisabled();
  await page.getByLabel('Review reason').fill('Requested again');
  await expect(confirm).toBeDisabled();
  await page.getByLabel(/original may still arrive/).check();
  await confirm.click();
  await expect(page.getByRole('alert')).toContainText('New delivery evidence');
  await expect(confirm).toHaveCount(0);
  expect(confirmations).toBe(1);
});

test('verified repair keeps operator input on failure and never submits a message', async ({ page }) => {
  const row = { id, applicationId: 'retail', tenantId: 'market', templateRevision: 'invoice:1', messageId: 'invoice-17',
    createdAt: '2026-12-19T10:00:00Z', state: 'Unknown', processing: 'Completed', attempts: 1 };
  const detail = { ...row, attempts: [], facts: [], links: [], audit: [], projected: true };
  await page.route('**/v1/deliveries?*', r => r.fulfill({ json: { rows: [row], issues: [], asOf: row.createdAt } }));
  await page.route('**/v1/deliveries/' + id, r => r.fulfill({ json: detail }));
  await page.route('**/v1/deliveries/*/preview', r => r.fulfill({ json: { previewId: id,
    decision: { current: 'Unknown', proposed: 'Delivered', canRepair: true, attempts: 1, facts: 2 } } }));
  let requests = 0;
  await page.route('**/v1/deliveries/*/repair', r => {
    expect(r.request().postDataJSON()).toEqual({ previewId: id, reason: 'Confirmed evidence' });
    if (++requests === 1) return r.fulfill({ status: 503, json: { error: 'Temporary issue' } });
    if (requests === 2) return r.fulfill({ status: 503, json: { error: 'Verification interrupted', accessUnavailable: true } });
    detail.state = 'Delivered';
    return r.fulfill({ json: {} });
  });
  await page.goto('/templates');
  await navigate(page, 'Usage and history');
  await page.getByText('Delivery review and repair', { exact: true }).click();
  await page.getByText('View timeline').click();
  await page.getByText('Preview recovery').click();
  const reason = page.getByLabel('Review reason');
  await reason.fill('Confirmed evidence');
  const repair = page.getByRole('button', { name: 'Rebuild status from verified evidence' });
  await repair.click();
  await expect(page.getByRole('alert')).toContainText('Temporary issue');
  await expect(reason).toHaveValue('Confirmed evidence');
  await repair.click();
  await expect(page.getByRole('alert')).toContainText('temporarily unavailable');
  await expect(page.getByRole('dialog')).toHaveCount(0);
  await page.getByRole('button', { name: 'Reload saved state' }).click();
  await expect(reason).toHaveValue('Confirmed evidence');
  await repair.click();
  await expect(page.getByRole('dialog').getByText('Delivered', { exact: true })).toBeVisible();
  await expect(repair).toHaveCount(0);
  expect(requests).toBe(3);
  await expect(page.locator('dialog :focus')).toHaveCount(1);
});

test('one refresh on tab return and the sender resume notice survives reload', async ({ page }) => {
  let resumed = false;
  let reads = 0;
  const asOf = '2026-12-19T10:00:00Z';
  await page.route('**/v1/deliveries?*', route => {
    reads++;
    return route.fulfill({ json: { rows: [], issues: [], resumes: [], asOf, more: false,
      incident: resumed ? null : { id, code: 190, opened: asOf } } });
  });
  await page.route('**/v1/deliveries/resume', route => {
    resumed = true;
    return route.fulfill({ json: {} });
  });
  await page.goto('/templates');
  await navigate(page, 'Exceptions and audit');
  const resume = page.getByRole('button', { name: 'Resume sender' });
  await expect(resume).toBeVisible();
  const before = reads;
  const refreshed = page.waitForResponse(r => r.url().includes('/v1/deliveries?'));
  await page.evaluate(() => {
    document.dispatchEvent(new Event('visibilitychange'));
    window.dispatchEvent(new Event('focus'));
  });
  await refreshed;
  await page.getByLabel('Repair record').fill('Canary verified');
  await page.getByLabel('I verified the canary').check();
  await resume.click();
  await expect(resume).toHaveCount(0);
  await expect(page.getByText('Sender resumed. No blocked message was resent.')).toBeVisible();
  expect(reads).toBe(before + 2);
});
