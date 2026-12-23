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
});
