import { SANKRAV_PALETTES, SANKRAV_SWATCHES } from '../../src/app/core/sankrav-theme-palettes';
import { expect, revision, test } from './fixtures';

function hexToRgb(hex: string): string {
  const raw = hex.replace('#', '');
  const r = parseInt(raw.slice(0, 2), 16);
  const g = parseInt(raw.slice(2, 4), 16);
  const b = parseInt(raw.slice(4, 6), 16);
  return `rgb(${r}, ${g}, ${b})`;
}

test('appearance popover controls remain clickable without sidebar occlusion at narrow widths', async ({ page }) => {
  await page.goto('/overview');
  for (const width of [320, 375, 520, 740, 960]) {
    await page.setViewportSize({ width, height: 800 });
    const trigger = page.getByRole('button', { name: 'Appearance settings' });
    await trigger.click();
    const popover = page.getByRole('dialog', { name: 'Appearance settings' });
    await expect(popover).toBeVisible();
    const buttons = popover.locator('button');
    const count = await buttons.count();
    expect(count).toBe(8);
    for (let i = 0; i < count; i++) {
      const hit = await buttons.nth(i).evaluate(el => {
        const rect = el.getBoundingClientRect();
        const top = document.elementFromPoint(rect.left + rect.width / 2, rect.top + rect.height / 2);
        return !!top && (top === el || el.contains(top));
      });
      expect(hit, `button ${i} at width ${width}px`).toBe(true);
    }
    await page.keyboard.press('Escape');
    await expect(popover).toHaveCount(0);
    await expect(trigger).toBeFocused();
  }
});

test('mobile view preserves environment and operator identity and matches all 10 theme canvases', async ({ page }) => {
  await page.setViewportSize({ width: 375, height: 812 });
  await page.goto('/overview');
  await expect(page.locator('.mb-topbar__mobile-meta')).toBeVisible();
  await expect(page.locator('.mb-topbar__mobile-meta')).toContainText(/simulation/i);
  await page.getByRole('button', { name: 'Account menu' }).click();
  await expect(page.locator('.mb-account')).toContainText('operator');
  await page.keyboard.press('Escape');

  for (const mode of ['light', 'dark'] as const) {
    for (const palette of SANKRAV_PALETTES) {
      await page.evaluate(([m, p]) => {
        localStorage.setItem('sankrav.theme.v1', m);
        localStorage.setItem('sankrav.messages.palette.v1', p);
      }, [mode, palette.id]);
      await page.reload();
      const actual = await page.evaluate(() => ({
        theme: document.documentElement.dataset['theme'],
        palette: document.documentElement.dataset['palette'],
        colorScheme: document.documentElement.style.colorScheme,
        bg: getComputedStyle(document.body).backgroundColor,
      }));
      expect(actual.theme).toBe(mode);
      expect(actual.palette).toBe(palette.id);
      expect(actual.colorScheme).toBe('');
      expect(actual.bg).toBe(hexToRgb(SANKRAV_SWATCHES[palette.id][mode].canvas));
    }
  }
});

test('long application IDs and mobile chart tables stay readable without clipping at 320px', async ({ page }) => {
  const longId = 'a'.repeat(40);
  await page.route('**/v1/applications', route => route.fulfill({
    json: {
      products: [{ applicationId: longId, enabled: true, tenants: ['market'] }],
      configured: [], grants: [], balances: [], periods: [], freezes: [], asOf: revision.observed,
    },
  }));
  await page.route('**/v1/usage?*', route => route.fulfill({
    json: {
      rows: [{
        day: '2026-12-20', application: longId, tenant: 'market', revision: 'r:1', market: 'IN',
        requested: 12, accepted: 12, sent: 12, delivered: 10, read: 6, failed: 1, blocked: 0,
        suppressed: 0, unknown: 0, pending: 0, retries: 0, unpriced: 0, estimate: '12', settled: '10', held: '0',
      }],
      next: null,
      metadata: { generation: 2, asOf: '2026-12-20T12:00:00Z', stale: false, snapshot: 'l1',
        filters: { from: '2026-12-20', to: '2026-12-20' } },
    },
  }));
  for (const width of [320, 1024]) {
    await page.setViewportSize({ width, height: 720 });
    await page.goto('/overview');
    const fits = await page.evaluate(() => {
      const wrap = document.querySelector<HTMLElement>('.mb-apps-table')?.parentElement;
      return document.documentElement.scrollWidth <= window.innerWidth
        && (!wrap || wrap.scrollWidth <= wrap.clientWidth + 1);
    });
    expect(fits, `width ${width}px`).toBe(true);
  }
  await page.setViewportSize({ width: 320, height: 720 });
  await page.getByText('View daily activity table').click();
  await expect(page.locator('.mb-chart-data td[data-label="Requested"]')).toHaveText('12');
});

test('pre-bootstrap startup script paints exact theme canvas before Angular main chunk runs', async ({ page }) => {
  await page.addInitScript(() => {
    localStorage.setItem('sankrav.theme.v1', 'dark');
    localStorage.setItem('sankrav.messages.palette.v1', 'cobalt');
  });
  await page.route('**/main-*.js', route => route.abort('failed'));
  await page.goto('/overview');
  const startup = await page.evaluate(() => ({
    theme: document.documentElement.dataset['theme'],
    palette: document.documentElement.dataset['palette'],
    canvasVar: document.documentElement.style.getPropertyValue('--sk-startup-canvas'),
    bg: getComputedStyle(document.body).backgroundColor,
  }));
  expect(startup.theme).toBe('dark');
  expect(startup.palette).toBe('cobalt');
  expect(startup.canvasVar).toBe(SANKRAV_SWATCHES['cobalt'].dark.canvas);
  expect(startup.bg).toBe(hexToRgb(SANKRAV_SWATCHES['cobalt'].dark.canvas));
});
