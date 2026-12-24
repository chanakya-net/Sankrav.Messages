import { expect, id, revision, session, test } from './fixtures';

test('deferred delivery loads exceptions=true on direct entry and attention queue inspect', async ({ page }) => {
  const queries: string[] = [];
  await page.route('**/v1/deliveries?*', route => {
    queries.push(new URL(route.request().url()).search);
    return route.fulfill({ json: { rows: [], issues: [], asOf: revision.observed, more: false } });
  });
  await page.goto('/exceptions');
  await expect.poll(() => queries.length).toBe(1);
  expect(queries[0]).toContain('exceptions=true');

  await page.route('**/v1/usage?*', route => route.fulfill({
    json: {
      rows: [{
        day: '2026-12-20', application: 'retail', tenant: 'market', revision: 'receipt:1', market: 'IN',
        requested: 10, accepted: 10, sent: 10, delivered: 8, read: 5, failed: 2, blocked: 0,
        suppressed: 0, unknown: 0, pending: 0, retries: 0, unpriced: 0, estimate: '10', settled: '8', held: '0',
      }],
      next: null,
      metadata: { generation: 2, asOf: '2026-12-20T12:00:00Z', stale: false, snapshot: 's2',
        filters: { from: '2026-12-20', to: '2026-12-20' } },
    },
  }));
  await page.goto('/overview');
  await page.getByRole('button', { name: 'Inspect', exact: true }).click();
  await expect.poll(() => queries.length).toBe(2);
  expect(queries[1]).toContain('exceptions=true');
  expect(queries[1]).toContain('application=retail');
});

test('test-message View timeline opens dispatch detail directly without list fallback', async ({ page }) => {
  let detailHits = 0;
  let listHits = 0;
  await page.route('**/v1/session', route => route.fulfill({
    json: { ...session, simulation: false, testRecipient: '+91 98765 43210' },
  }));
  await page.route('**/v1/test-messages', route => route.fulfill({
    status: 202,
    json: { requestId: 'req-1', dispatchId: id, state: 'Accepted' },
  }));
  await page.route('**/v1/deliveries?*', route => {
    listHits++;
    return route.fulfill({ json: { rows: [], issues: [], asOf: revision.observed, more: false } });
  });
  await page.route('**/v1/deliveries/' + id, route => {
    detailHits++;
    return route.fulfill({
      json: {
        id, applicationId: 'retail', tenantId: 'market', templateRevision: 'hello_world:1', messageId: 'msg-1',
        createdAt: revision.observed, expiresAt: revision.observed, locale: 'en-US', policy: 'MetaTest',
        state: 'Accepted', processing: 'Queued', callbacks: true, projected: true, attempts: [], facts: [], audit: [],
      },
    });
  });
  await page.goto('/templates');
  await page.getByRole('button', { name: 'Test send', exact: true }).click();
  await page.getByRole('button', { name: 'Send Test Message' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Send once', exact: true }).click();
  await page.getByRole('button', { name: 'View timeline' }).click();
  await expect(page.locator('#delivery-heading')).toBeVisible();
  expect(detailHits).toBe(1);
  expect(listHits).toBe(0);
  await page.getByRole('button', { name: 'Back to results' }).click();
  await expect(page.getByText('No matching requests. Try another filter.')).toBeVisible();
  await expect(page.locator('#delivery-results')).toBeFocused();
});

test('timeline overlays usage, preserves results and closes with Escape or the close button', async ({ page }, info) => {
  if (info.project.name === 'mobile') await page.setViewportSize({ width: 390, height: 844 });
  const createdAt = '2026-12-24T16:07:59Z';
  const row = { id, applicationId: 'sankrav-garage', tenantId: '', templateRevision: 'garage_document_ready:1',
    messageId: id, createdAt, state: 'Accepted', processing: 'Completed', attempts: 1 };
  const detail = { ...row, locale: 'en-US', policy: 'MetaTest', environment: 'metatest', destination: '••••0000',
    expiresAt: '2026-12-24T16:12:58Z', callbacks: false, projected: true, facts: [], links: [], audit: [],
    attempts: [{ number: 1, startedAt: createdAt, acceptedAt: '2026-12-24T16:08:01Z', result: 'Accepted' }] };
  await page.route('**/v1/deliveries?*', route => route.fulfill({ json: { rows: [row], issues: [], asOf: createdAt } }));
  await page.route('**/v1/deliveries/' + id, route => route.fulfill({ json: detail }));
  await page.goto('/usage');
  await page.getByText('Delivery review and repair', { exact: true }).click();
  const open = page.getByRole('button', { name: 'View timeline' });
  await open.click();
  const dialog = page.getByRole('dialog', { name: 'Delivery timeline' });
  await expect(dialog).toBeVisible();
  await expect(dialog.getByText(/Delivery remains unconfirmed/)).toBeVisible();
  await expect(dialog.getByText('Accepted by WhatsApp')).toBeVisible();
  await expect(page.locator('#delivery-' + id)).toBeVisible();
  if (process.env['MB_TIMELINE_EVIDENCE'])
    await page.screenshot({ path: '.ui-audit/timeline-' + info.project.name + '.png', scale: 'css' });
  await dialog.getByText('Request details').click();
  await expect(dialog.getByText(id)).toBeVisible();
  await dialog.getByText(/Audit history/).click();
  await dialog.getByText('No reviews recorded.').scrollIntoViewIfNeeded();
  if (process.env['MB_TIMELINE_EVIDENCE'])
    await page.screenshot({ path: '.ui-audit/expanded-' + info.project.name + '.png', scale: 'css' });
  expect(await dialog.evaluate(el => el.scrollWidth <= el.clientWidth)).toBeTruthy();
  await page.keyboard.press('Escape');
  await expect(dialog).toHaveCount(0);
  await expect(open).toBeFocused();
  await open.click();
  await dialog.getByRole('button', { name: 'Close timeline' }).click();
  await expect(open).toBeFocused();
});

test('retry from the exceptions dialog reloads that request and restores focus', async ({ page }) => {
  const row = { id, applicationId: 'garage', templateRevision: 'receipt:1', messageId: id, createdAt: revision.observed,
    state: 'Accepted', processing: 'Completed', attempts: 1 };
  await page.route('**/v1/deliveries?*', r => r.fulfill({ json: { rows: [row], issues: [], asOf: revision.observed } }));
  let reads = 0;
  await page.route('**/v1/deliveries/' + id, r => {
    if (++reads === 2) return r.fulfill({ status: 503, json: { error: 'Temporary issue' } });
    return r.fulfill({ json: { ...row, state: reads > 2 ? 'Delivered' : 'Accepted', attempts: [], facts: [], audit: [], links: [] } });
  });
  await page.goto('/exceptions');
  await page.getByRole('button', { name: 'View timeline' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByText('Refresh timeline').click();
  await dialog.getByText('Reload saved state').click();
  await expect(dialog.getByText('Delivered', { exact: true })).toBeVisible();
  await expect(dialog.locator(':focus')).toHaveCount(1);
  expect(reads).toBe(3);
});
