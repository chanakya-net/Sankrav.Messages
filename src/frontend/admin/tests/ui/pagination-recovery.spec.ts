import { expect, session, test } from './fixtures';

const manager = { ...session, login: 'ravi', role: 'TemplateManager',
  capabilities: ['Session', 'Templates', 'Author', 'Review', 'Summaries'] };

for (const status of [400, 410, 503]) {
  test('summary paging recovers from ' + status + ' without advancing or replaying expired cursors', async ({ page }) => {
    const seen: string[] = [];
    await page.route('**/v1/session', route => route.fulfill({ json: manager }));
    await page.route('**/v1/summaries/overview*', route => {
      const cursor = new URL(route.request().url()).searchParams.get('cursor') || '';
      seen.push(cursor);
      if (cursor === 'third') return route.fulfill({ status, json: { error: 'Refresh this summary.' } });
      return route.fulfill({ json: { asOf: '2026-12-20T00:00:00Z', rows: [{ application: 'retail' }],
        next: cursor ? 'third' : 'second' } });
    });
    await page.goto('/overview');
    const next = page.getByRole('button', { name: 'Next', exact: true });
    await next.click();
    await expect(page.getByText('Page 2')).toBeVisible();
    await next.click();
    await expect(page.getByText(/Unavailable. Check your filters/)).toBeVisible();
    await expect(page.getByText(status === 503 ? 'Page 2' : 'Page 1')).toBeVisible();
    await page.getByRole('button', { name: status === 503 ? 'Reload saved state' : 'Refresh', exact: true }).click();
    await expect(page.locator('table')).toContainText('retail');
    expect(seen).toEqual(['', 'second', 'third', status === 503 ? 'second' : '']);
  });
}
