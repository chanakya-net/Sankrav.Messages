import type { Page } from '@playwright/test';
import { expect, session, test } from './fixtures';

async function isFocusedElementUnobscured(page: Page): Promise<boolean> {
  return page.evaluate(() => {
    const active = document.activeElement as HTMLElement | null;
    const header = document.querySelector<HTMLElement>('.mb-topbar');
    if (!active || !header) return false;
    const r = active.getBoundingClientRect();
    const headerBottom = header.getBoundingClientRect().bottom;
    const top = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
    return r.top >= headerBottom - 1 && r.bottom <= window.innerHeight + 1 && !!top && (top === active || active.contains(top));
  });
}

test('reverse Shift+Tab keeps focused controls visible below wrapped mobile topbar and updates on resize', async ({ page }) => {
  const longScope = 'production-retail-notifications-tenant-01:MetaTest:123456789012345678';
  await page.route('**/v1/session', route => route.fulfill({ json: { ...session, scope: longScope } }));
  await page.route('**/v1/usage?*', route => route.fulfill({
    json: {
      rows: [
        {
          day: '2026-12-20', application: 'retail', tenant: 'market', revision: 'r:1', market: 'IN',
          requested: 10, accepted: 10, sent: 10, delivered: 8, read: 5, failed: 2, blocked: 0,
          suppressed: 0, unknown: 0, pending: 0, retries: 0, unpriced: 0, estimate: '10', settled: '8', held: '0',
        },
        {
          day: '2026-12-20', application: 'garage', tenant: 'market', revision: 'r:1', market: 'IN',
          requested: 5, accepted: 5, sent: 5, delivered: 4, read: 2, failed: 1, blocked: 0,
          suppressed: 0, unknown: 0, pending: 0, retries: 0, unpriced: 0, estimate: '5', settled: '4', held: '0',
        },
      ],
      next: null,
      metadata: { generation: 2, asOf: '2026-12-20T12:00:00Z', stale: false, snapshot: 'kbd-1',
        filters: { from: '2026-12-20', to: '2026-12-20' } },
    },
  }));

  await page.setViewportSize({ width: 320, height: 640 });
  await page.goto('/overview');
  await page.getByRole('link', { name: 'Skip to main content' }).focus();
  await page.keyboard.press('Enter');

  let reachedInspect = false;
  for (let i = 0; i < 40; i++) {
    await page.keyboard.press('Tab');
    const text = await page.evaluate(() => (document.activeElement as HTMLElement | null)?.innerText?.trim() ?? '');
    if (text === 'Inspect') {
      reachedInspect = true;
      expect(await isFocusedElementUnobscured(page), 'Inspect visible on forward Tab at 320px').toBe(true);
      break;
    }
  }
  expect(reachedInspect).toBe(true);

  let reachedReview = false;
  for (let i = 0; i < 25; i++) {
    await page.keyboard.press('Shift+Tab');
    const text = await page.evaluate(() => (document.activeElement as HTMLElement | null)?.innerText?.trim() ?? '');
    if (text === 'Review in exceptions') {
      reachedReview = true;
      expect(await isFocusedElementUnobscured(page), 'Review in exceptions visible on Shift+Tab at 320px').toBe(true);
      break;
    }
  }
  expect(reachedReview).toBe(true);

  await page.setViewportSize({ width: 375, height: 660 });
  await expect.poll(async () => page.evaluate(() => {
    const header = document.querySelector<HTMLElement>('.mb-topbar');
    const pad = parseFloat(getComputedStyle(document.documentElement).scrollPaddingTop);
    return !!header && pad >= header.getBoundingClientRect().height + 10;
  })).toBe(true);
});
