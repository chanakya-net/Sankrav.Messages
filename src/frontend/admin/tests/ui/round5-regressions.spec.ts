import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { expect, revision, session, test } from './fixtures';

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

test('skip link focuses main visibly below sticky topbar without pushing history and restores fragment Back', async ({ page }) => {
  await page.route('**/v1/session', route => route.fulfill({
    json: { ...session, scope: 'production-retail-notifications-tenant-01:MetaTest:123456789012345678' },
  }));
  for (const width of [1440, 320]) {
    await page.setViewportSize({ width, height: 800 });
    await page.goto('/overview');
    const skip = page.getByRole('link', { name: 'Skip to main content' });
    await skip.focus();
    await page.keyboard.press('Enter');
    await expect(page.locator('#main-content')).toBeFocused();
    await expect(page).toHaveURL('/overview');
    const headingVisible = await page.evaluate(() => {
      const h1 = document.querySelector<HTMLElement>('main h1');
      const header = document.querySelector<HTMLElement>('.mb-topbar');
      if (!h1 || !header) return false;
      const hr = h1.getBoundingClientRect();
      const top = document.elementFromPoint(hr.left + 8, hr.top + hr.height / 2);
      return hr.top >= header.getBoundingClientRect().bottom - 1 && !!top && (top === h1 || h1.contains(top));
    });
    expect(headingVisible, `heading hit-test at ${width}px`).toBe(true);

    await page.keyboard.press('Tab');
    const focusVisible = await page.evaluate(() => {
      const active = document.activeElement as HTMLElement | null;
      const header = document.querySelector<HTMLElement>('.mb-topbar');
      if (!active || !header) return false;
      const r = active.getBoundingClientRect();
      const top = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
      return r.top >= header.getBoundingClientRect().bottom - 1 && !!top && (top === active || active.contains(top));
    });
    expect(focusVisible, `first Tab focus hit-test at ${width}px`).toBe(true);
  }

  await page.evaluate(() => {
    location.hash = '#section-note';
  });
  await expect(page).toHaveURL('/overview#section-note');

  await page.getByRole('button', { name: 'Templates', exact: true }).click();
  await page.locator('#new').click();
  await page.getByRole('button', { name: 'Next', exact: true }).click();
  await page.locator('#body').fill('Fragment draft text');

  await page.evaluate(() => history.go(-2));
  await page.getByRole('dialog').getByRole('button', { name: 'Stay', exact: true }).click();
  await expect(page).toHaveURL('/templates');
  await expect(page.getByRole('heading', { name: 'New utility template' })).toBeVisible();
  await expect(page.locator('#body')).toHaveValue('Fragment draft text');

  await page.evaluate(() => history.go(-2));
  await page.getByRole('dialog').getByRole('button', { name: 'Discard', exact: true }).click();
  await expect(page).toHaveURL('/overview');
});

test('retained release reason survives application switch and prompts before finance chart reload', async ({ page }) => {
  const period = {
    id: 'dec', app: 'retail', start: '2026-12-01', end: '2026-12-31', limit: '1000', available: '600',
    settled: '350', held: '50', version: 1, paused: false, freeze: null, threshold: 0, renewal: '1000',
  };
  await page.route('**/v1/applications/*/budget', route => route.fulfill({
    json: { period, nextReset: null, pricingUnavailable: 0, rates: [], oldestReservations: [] },
  }));
  await page.route('**/v1/applications/*/ledger*', route => route.fulfill({ json: { entries: [], next: null } }));
  await page.route('**/v1/statements', route => route.fulfill({
    json: [{
      id: 7, application: 'retail', month: '2026-12-01', revision: 1, variance: '12.50', payable: '100',
      ledger: '87.50', pending: '0', actor: 'operator', frozen: true, source: '{}', releasedBy: null,
    }],
  }));
  const budgetChunk = findChunk('66%');
  await page.route('**/' + budgetChunk, route => route.abort('failed'), { times: 1 });

  await page.goto('/budgets');
  await expect(page.getByText('Could not load budget chart.')).toBeVisible();
  await page.locator('details summary', { hasText: 'retail (2026-12-01, Revision 1)' }).click();
  const reason = page.getByLabel('Release reason');
  await reason.fill('Unsaved release rationale');

  await page.getByRole('combobox', { name: 'Application' }).selectOption('garage');
  await expect(reason).toHaveValue('Unsaved release rationale');

  await page.getByRole('button', { name: 'Reload page' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Stay', exact: true }).click();
  await expect(reason).toHaveValue('Unsaved release rationale');

  await page.getByRole('button', { name: 'Reload page' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Reload and discard', exact: true }).click();
  await expect(page.locator('mb-budget-chart canvas')).toBeVisible();
});

test('multi-app duplicate attempt deliveries remain actionable in Attention queue and suppressed in Event mode', async ({ page }) => {
  await page.route('**/v1/usage?*', route => route.fulfill({
    json: {
      rows: [
        {
          day: '2026-12-20', application: 'retail', tenant: 'market', revision: 'r:1', market: 'IN',
          requested: 1, accepted: 2, sent: 2, delivered: 2, read: 2, failed: 0, blocked: 0,
          suppressed: 0, unknown: 0, pending: 0, retries: 1, unpriced: 0, estimate: '2', settled: '2', held: '0',
        },
        {
          day: '2026-12-20', application: 'retail', tenant: 'other', revision: 'r:1', market: 'IN',
          requested: 1, accepted: 1, sent: 1, delivered: 0, read: 0, failed: 1, blocked: 0,
          suppressed: 0, unknown: 0, pending: 0, retries: 0, unpriced: 0, estimate: '1', settled: '0', held: '0',
        },
        {
          day: '2026-12-20', application: 'garage', tenant: 'market', revision: 'r:1', market: 'IN',
          requested: 10, accepted: 0, sent: 0, delivered: 0, read: 0, failed: 0, blocked: 0,
          suppressed: 0, unknown: 0, pending: 10, retries: 0, unpriced: 0, estimate: '0', settled: '0', held: '0',
        },
      ],
      next: null,
      metadata: { generation: 2, asOf: '2026-12-20T12:00:00Z', stale: false, snapshot: 'dup-multi',
        filters: { from: '2026-12-20', to: '2026-12-20' } },
    },
  }));
  const deliveryUrls: string[] = [];
  await page.route('**/v1/deliveries*', route => {
    deliveryUrls.push(route.request().url());
    return route.fulfill({ json: { rows: [], issues: [], asOf: revision.observed, more: false } });
  });

  await page.goto('/overview');
  await expect(page.locator('.mb-metric-strip')).toContainText('Review in exceptions');
  await expect(page.locator('.mb-metric-strip')).toContainText('Duplicate attempt deliveries');
  const attention = page.locator('section.panel', { hasText: 'Attention queue' });
  await expect(attention).toContainText('retail');
  await expect(attention).toContainText('1 issue');
  await expect(attention).toContainText('Duplicate attempts');
  await expect(attention).toContainText('app totals:');
  const retailRow = page.locator('.mb-apps-table tbody tr', { hasText: 'retail' });
  await expect(retailRow).toContainText('1 failed, 0 blocked');
  await expect(retailRow).toContainText('Duplicate attempt deliveries');

  await page.getByRole('button', { name: /More filters/ }).click();
  await page.getByLabel('Time basis').selectOption('true');
  await page.getByRole('button', { name: 'Apply filters' }).click();
  await expect(attention).not.toContainText('Duplicate attempts');
  await expect(attention).toContainText('1 issue');

  await page.getByLabel('Time basis').selectOption('');
  await page.getByRole('button', { name: 'Apply filters' }).click();
  await attention.getByRole('button', { name: 'Inspect' }).click();
  await expect.poll(() => deliveryUrls.some(u => u.includes('exceptions=true') && u.includes('application=retail'))).toBe(true);
});
