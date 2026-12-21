import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { expect, session, test } from './fixtures';

const wwwroot = join(process.cwd(), '../../backend/src/MessageBridge.Admin/wwwroot');

function findChunk(marker: string): string {
  const matches: string[] = [];
  for (const name of readdirSync(wwwroot)) {
    if (name.startsWith('chunk-') && name.endsWith('.js') && readFileSync(join(wwwroot, name), 'utf8').includes(marker)) {
      matches.push(name);
    }
  }
  if (matches.length !== 1) throw new Error(`Expected 1 chunk matching "${marker}", found ${matches.length}`);
  return matches[0];
}

test('branched history after Back preserves editor and restores /templates on Stay', async ({ page }) => {
  await page.goto('/applications');
  await page.getByRole('button', { name: 'Overview', exact: true }).click();
  await expect(page).toHaveURL('/overview');
  await page.getByRole('button', { name: 'Usage and history', exact: true }).click();
  await expect(page).toHaveURL('/usage');
  await page.goBack();
  await expect(page).toHaveURL('/overview');

  await page.getByRole('button', { name: 'Templates', exact: true }).click();
  await page.locator('#new').click();
  await page.getByRole('button', { name: 'Next', exact: true }).click();
  await page.locator('#body').fill('Branched draft text');
  const idx = await page.evaluate(() => history.state?.mbIdx);
  expect(typeof idx).toBe('number');

  await page.goBack();
  await page.getByRole('dialog').getByRole('button', { name: 'Stay', exact: true }).click();
  await expect(page).toHaveURL('/templates');
  await expect(page.getByRole('heading', { name: 'New utility template' })).toBeVisible();
  await expect(page.locator('#body')).toHaveValue('Branched draft text');

  await page.goBack();
  await page.getByRole('dialog').getByRole('button', { name: 'Discard', exact: true }).click();
  await expect(page).toHaveURL('/overview');
});

test('submission-basis multi-attempt deliveries display attempt counts instead of 200% conversion', async ({ page }) => {
  await page.route('**/v1/usage?*', route => route.fulfill({
    json: {
      rows: [{
        day: '2026-12-20', application: 'retail', tenant: 'market', revision: 'r:1', market: 'IN',
        requested: 1, accepted: 2, sent: 2, delivered: 2, read: 2, failed: 0, blocked: 0,
        suppressed: 0, unknown: 0, pending: 0, retries: 1, unpriced: 0, estimate: '2', settled: '2', held: '0',
      }],
      next: null,
      metadata: { generation: 2, asOf: '2026-12-20T12:00:00Z', stale: false, snapshot: 'dup-1',
        filters: { from: '2026-12-20', to: '2026-12-20' } },
    },
  }));
  await page.goto('/overview');
  await expect(page.locator('.mb-metric-strip')).toContainText('Delivered attempts');
  await expect(page.locator('.mb-metric-strip')).toContainText('1 requested · 1 retry');
  await expect(page.locator('.mb-metric-strip')).toContainText('Duplicate attempt deliveries');
  await expect(page.locator('.mb-metric-strip')).not.toContainText('200%');
  await expect(page.locator('.mb-metric--good')).toHaveCount(0);
  await expect(page.locator('.mb-apps-table')).not.toContainText('200%');
  await page.getByRole('button', { name: 'Rates %' }).click();
  await page.getByText('View daily rates table').click();
  await expect(page.locator('mb-daily-activity-chart .mb-chart-data')).not.toContainText('200%');
  await expect(page.locator('mb-daily-activity-chart .mb-chart-data')).toContainText('—');
});

test('finance chart recovery confirms before discarding unsaved statement JSON', async ({ page }) => {
  const period = {
    id: 'dec', app: 'retail', start: '2026-12-01', end: '2026-12-31', limit: '1000', available: '600',
    settled: '350', held: '50', version: 1, paused: false, freeze: null, threshold: 0, renewal: '1000',
  };
  await page.route('**/v1/applications/*/budget', route => route.fulfill({
    json: { period, nextReset: null, pricingUnavailable: 0, rates: [], oldestReservations: [] },
  }));
  await page.route('**/v1/applications/*/ledger*', route => route.fulfill({ json: { entries: [], next: null } }));
  await page.route('**/v1/statements', route => route.fulfill({ json: [] }));
  const budgetChunk = findChunk('66%');
  await page.route('**/' + budgetChunk, route => route.abort('failed'), { times: 1 });

  await page.goto('/budgets');
  await expect(page.getByText('Could not load budget chart.')).toBeVisible();
  const textarea = page.getByLabel('Monthly JSON statement');
  await textarea.fill('{"entered":"operator input"}');

  await page.getByRole('button', { name: 'Reload page' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Stay', exact: true }).click();
  await expect(textarea).toHaveValue('{"entered":"operator input"}');

  await page.getByRole('button', { name: 'Reload page' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Reload and discard', exact: true }).click();
  await expect(page.locator('mb-budget-chart canvas')).toBeVisible();
});

test('long valid workspace scope label wraps cleanly without overflow at 320px and 375px', async ({ page }) => {
  await page.route('**/v1/session', route => route.fulfill({
    json: { ...session, scope: 'production-retail-notifications-tenant-01:MetaTest:123456789012345678' },
  }));
  for (const width of [320, 375]) {
    await page.setViewportSize({ width, height: 800 });
    await page.goto('/overview');
    const meta = page.locator('.mb-topbar__mobile-meta');
    await expect(meta).toBeVisible();
    await expect(meta).toContainText('production-retail-notifications-tenant-01');
    await expect(meta).toContainText('123456789012345678');
    const overflows = await page.evaluate(() => document.documentElement.scrollWidth > window.innerWidth);
    expect(overflows, `width ${width}px`).toBe(false);
  }
});

test('mobile daily and mixed-empty overview placeholders match final panel geometry', async ({ page }) => {
  await page.setViewportSize({ width: 320, height: 1400 });
  await page.route('**/v1/usage?*', route => route.fulfill({
    json: {
      rows: [{
        day: '2026-12-20', application: 'retail', tenant: 'market', revision: 'r:1', market: 'IN',
        requested: 10, accepted: 10, sent: 10, delivered: 9, read: 6, failed: 0, blocked: 0,
        suppressed: 0, unknown: 0, pending: 0, retries: 0, unpriced: 0, estimate: '10', settled: '9', held: '0',
      }],
      next: null,
      metadata: { generation: 2, asOf: '2026-12-20T12:00:00Z', stale: false, snapshot: 'g1',
        filters: { from: '2026-12-20', to: '2026-12-20' } },
    },
  }));
  let release: (() => void) | undefined;
  const gate = new Promise<void>(resolve => {
    release = resolve;
  });
  const dailyChunk = findChunk('View daily rates table');
  const overviewChunk = findChunk('View delivery outcomes table');
  const hold = async (route: { fallback: () => Promise<void> }) => {
    await gate;
    return route.fallback();
  };
  await page.route('**/' + dailyChunk, hold);
  await page.route('**/' + overviewChunk, hold);

  await page.goto('/overview');
  await expect(page.getByText('Loading daily delivery trend…')).toBeVisible();
  await expect(page.getByText('Loading delivery outcomes…')).toBeVisible();
  const dailyPanel = page.locator('section.panel', { hasText: 'Daily activity' }).first();
  const budgetPanel = page.locator('section.panel', { hasText: 'Budget allocation by product' }).first();
  const dailyBefore = (await dailyPanel.boundingBox())?.height ?? 0;
  const budgetBefore = (await budgetPanel.boundingBox())?.height ?? 0;
  expect(dailyBefore).toBeGreaterThan(100);
  expect(budgetBefore).toBeGreaterThan(100);

  await budgetPanel.scrollIntoViewIfNeeded();
  release?.();
  await expect(page.locator('mb-daily-activity-chart canvas')).toBeVisible();
  await expect(page.locator('mb-overview-charts canvas')).toBeVisible();
  const dailyAfter = (await dailyPanel.boundingBox())?.height ?? 0;
  const budgetAfter = (await budgetPanel.boundingBox())?.height ?? 0;

  expect(Math.abs(dailyAfter - dailyBefore)).toBeLessThan(12);
  expect(Math.abs(budgetAfter - budgetBefore)).toBeLessThan(12);
});
