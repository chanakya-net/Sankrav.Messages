import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { expect, revision, test } from './fixtures';

const wwwroot = join(process.cwd(), '../../backend/src/MessageBridge.Admin/wwwroot');

function findDailyChartChunk(): string {
  const matches = readdirSync(wwwroot).filter(
    name => name.startsWith('chunk-') && name.endsWith('.js')
      && readFileSync(join(wwwroot, name), 'utf8').includes('View daily rates table'),
  );
  if (matches.length !== 1) throw new Error('Expected 1 daily-activity-chart lazy chunk, found ' + matches.length);
  return matches[0];
}

test('event-basis filter sends events=true and omits invalid cross-cohort rates on mixed volumes', async ({ page }) => {
  const usageUrls: string[] = [];
  await page.route('**/v1/usage?*', route => {
    usageUrls.push(route.request().url());
    return route.fulfill({
      json: {
        rows: [{
          day: '2026-12-20', application: 'retail', tenant: 'market', revision: 'receipt:1', market: 'IN',
          requested: 1, accepted: 1, sent: 1, delivered: 7, read: 9, failed: 0, blocked: 0,
          suppressed: 0, unknown: 0, pending: 0, retries: 0, unpriced: 0, estimate: '1', settled: '7', held: '0',
        }],
        next: null,
        metadata: { generation: 2, asOf: '2026-12-20T12:00:00Z', stale: false, snapshot: 'ev-1',
          filters: { from: '2026-12-20', to: '2026-12-20' } },
      },
    });
  });
  await page.goto('/overview');
  await page.getByRole('button', { name: /More filters/ }).click();
  await page.getByLabel('Time basis').selectOption('true');
  await page.getByRole('button', { name: 'Apply filters' }).click();
  await expect.poll(() => usageUrls.some(u => u.includes('events=true'))).toBe(true);
  await expect(page.locator('.mb-metric-strip')).toContainText('Delivered in window');
  await expect(page.locator('.mb-metric-strip')).not.toContainText('700%');
  await expect(page.locator('.mb-metric-strip')).not.toContainText('128.6%');
  await expect(page.locator('.mb-apps-table')).not.toContainText('700%');
  await expect(page.getByRole('button', { name: 'Rates %' })).toHaveCount(0);
});

test('finance preserves unsaved statement JSON and usage defers delivery review', async ({ page }) => {
  await page.route('**/v1/applications/*/budget', route => route.fulfill({
    json: { period: null, nextReset: null, pricingUnavailable: 0, rates: [], oldestReservations: [] },
  }));
  await page.route('**/v1/statements', route => route.fulfill({ json: [] }));
  await page.goto('/budgets');
  const textarea = page.getByLabel('Monthly JSON statement');
  await textarea.fill('{"entered":"operator input"}');
  await page.getByRole('combobox', { name: 'Application' }).selectOption('retail');
  await expect(textarea).toHaveValue('{"entered":"operator input"}');

  let deliveryRequests = 0;
  await page.route('**/v1/deliveries*', route => {
    deliveryRequests++;
    return route.fulfill({ json: { rows: [], issues: [], asOf: revision.observed, more: false } });
  });
  await page.getByRole('button', { name: 'Usage and history' }).click();
  await expect(page.getByRole('heading', { name: 'Usage and history' })).toBeVisible();
  expect(deliveryRequests).toBe(0);
  await page.getByText('Delivery review and repair').click();
  await expect.poll(() => deliveryRequests).toBe(1);
});

test('rejected Back preserves preceding history entry', async ({ page }) => {
  await page.goto('/applications');
  await page.getByRole('button', { name: 'Overview', exact: true }).click();
  await expect(page).toHaveURL('/overview');
  await page.getByRole('button', { name: 'Templates', exact: true }).click();
  await page.locator('#new').click();
  await page.getByRole('button', { name: 'Next', exact: true }).click();
  await page.locator('#body').fill('Unsaved draft text');
  await page.goBack();
  await page.getByRole('dialog').getByRole('button', { name: 'Stay', exact: true }).click();
  await expect(page).toHaveURL('/templates');
  await page.goBack();
  await page.getByRole('dialog').getByRole('button', { name: 'Discard', exact: true }).click();
  await expect(page).toHaveURL('/overview');
});

test('failed chart lazy chunk displays recovery alert and loads chart after reload', async ({ page }) => {
  await page.route('**/v1/usage?*', route => route.fulfill({
    json: {
      rows: [{
        day: '2026-12-20', application: 'retail', tenant: 'market', revision: 'r:1', market: 'IN',
        requested: 10, accepted: 10, sent: 10, delivered: 9, read: 6, failed: 0, blocked: 0,
        suppressed: 0, unknown: 0, pending: 0, retries: 0, unpriced: 0, estimate: '10', settled: '9', held: '0',
      }],
      next: null,
      metadata: { generation: 2, asOf: '2026-12-20T12:00:00Z', stale: false, snapshot: 'c1',
        filters: { from: '2026-12-20', to: '2026-12-20' } },
    },
  }));
  const chunk = findDailyChartChunk();
  await page.route('**/' + chunk, route => route.abort('failed'), { times: 1 });
  await page.goto('/overview');
  await expect(page.getByText('Could not load daily trend chart.')).toBeVisible();
  await page.getByRole('button', { name: 'Reload page' }).click();
  await expect(page.locator('mb-daily-activity-chart canvas')).toBeVisible();
});
