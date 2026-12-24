import { captureAccess, expect, path, revision, session, test } from './fixtures';

const manager = { ...session, login: 'ravi', role: 'TemplateManager',
  capabilities: ['Session', 'Templates', 'Author', 'Review', 'Summaries'] };

test('manager deep links cannot mount any Admin view or prefetch its data', async ({ page }) => {
  const requests: string[] = [];
  page.on('request', request => {
    const url = new URL(request.url());
    if (url.pathname.startsWith('/v1/')) requests.push(url.pathname);
  });
  await page.route('**/v1/session', route => route.fulfill({ json: manager }));
  for (const section of ['people', 'budgets']) {
    await page.goto('/' + section);
    await expect(page.getByRole('heading', { name: 'Access restricted' })).toBeVisible();
    await expect(page.locator('nav')).not.toContainText(/audit|People|Budgets/);
    await expect(page.locator('header')).toContainText('Template Manager');
  }
  expect(requests).toEqual(['/v1/session', '/v1/session']);
  await page.getByRole('button', { name: 'Return to Templates' }).click();
  await expect(page.locator('#new')).toBeVisible();
  await expect(page).toHaveURL('/templates');
});

test('manager can review a draft with restricted impact and history, without any publication controls', async ({ page }, info) => {
  await page.route('**/v1/session', route => route.fulfill({ json: { ...manager, testRecipient: 'must-not-display' } }));
  await page.route('**' + path, route => route.fulfill({
    json: {
      revision: { ...revision, status: 'Draft', canSync: false, category: undefined, providerName: undefined },
      issues: [], operation: null,
    },
  }));
  await page.route('**' + path + '/impact', route => route.fulfill({
    json: { asOf: revision.observed, rows: [
      { applicationId: 'retail', current: 1, eligible: false, enabled: true },
      { applicationId: 'garage', current: 3, eligible: false, enabled: false },
    ] },
  }));
  await page.goto('/templates');
  await expect(page.locator('#new')).toBeVisible();
  await captureAccess(page, info, 'manager');
  await expect(page.locator('#import, mb-test-message')).toHaveCount(0);
  await page.locator('[data-id]').click();
  await expect(page.locator('#save')).toBeVisible();
  await expect(page.locator('#review')).not.toContainText('Provider category');
  await expect(page.locator('mb-publication, mb-test-message, #publish, #disable, #retire')).toHaveCount(0);
  await expect(page.getByText('Published versions')).toBeVisible();
  await expect(page.getByRole('checkbox', { name: 'retail' })).toBeVisible();
  await expect(page.getByRole('checkbox', { name: 'garage' })).toHaveCount(0);
  const paused = page.locator('.row').filter({ hasText: 'garage' });
  await expect(paused).toContainText('Paused');
  await expect(paused).toContainText('v3');
  await page.getByRole('button', { name: 'View history' }).click();
  await expect(page.getByText('Created · edit 1')).toBeVisible();
  await page.locator('#submit').click();
  await expect(page.getByRole('dialog')).toContainText('local simulation');
  await page.getByRole('button', { name: 'Cancel' }).click();
});

const report = { asOf: '2026-12-20T00:00:00Z', from: '2026-12-01', to: '2026-12-31', zone: 'Asia/Kolkata' };
const stats = { application: 'Retail', requested: 42, sent: 41, delivered: 40, read: 12, failed: 1, blocked: 0 };
const views = {
  overview: [stats, '42'],
  applications: [{ application: 'Retail', enabled: true, key: 'receipt', number: 3, locale: 'en-IN', variant: 'Text' }, 'v3'],
  usage: [{ ...stats, day: '2026-12-20', template: 'receipt', status: 'Delivered' }, 'receipt'],
  exceptions: [{ application: 'Retail', category: 'Suppressed', count: 4 }, 'Suppressed'],
} as const;

test('manager screens request only narrow summaries and show unavailable data without inventing counts', async ({ page }) => {
  const requests: string[] = [];
  await page.route('**/v1/session', route => route.fulfill({ json: manager }));
  await page.route('**/v1/**', route => {
    const key = new URL(route.request().url()).pathname;
    if (!key.startsWith('/v1/session')) requests.push(key);
    return route.fallback();
  });
  for (const [area, [row, evidence]] of Object.entries(views)) {
    await page.route('**/v1/summaries/' + area, route => route.fulfill({ json: { ...report, rows: [row] } }));
    await page.goto('/' + area);
    await expect(page.locator('table')).toContainText(evidence);
    await expect(page.locator('mb-delivery, mb-operations, mb-team')).toHaveCount(0);
    await expect(page.locator('body')).not.toContainText(/ledger|merchant|audit|export/i);
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
  }
  expect(requests).toEqual([]);
  await page.route('**/v1/summaries/exceptions', route => route.fulfill({ status: 503, json: { error: 'Summary unavailable' } }));
  await page.getByRole('button', { name: 'Refresh' }).click();
  await expect(page.getByText(/Unavailable. Check your filters/)).toBeVisible();
  await expect(page.locator('table')).toHaveCount(0);
});

test('permission denial refreshes capabilities once, drops the stale view and never replays', async ({ page }) => {
  let reads = 0;
  let mutations = 0;
  await page.route('**/v1/session', route => route.fulfill({ json: ++reads === 1 ? session : manager }));
  await page.route('**/v1/team', route => {
    mutations++;
    return route.fulfill({ status: 403, json: { error: 'PermissionDenied' } });
  });
  await page.goto('/people');
  await expect(page.getByRole('heading', { name: 'Access restricted' })).toBeVisible();
  await expect(page.locator('header')).toContainText('Template Manager');
  await expect(page.locator('mb-team')).toHaveCount(0);
  expect(reads).toBe(2);
  expect(mutations).toBe(1);
});

test('saving a draft with a previously suggested paused app requires an explicit save and drops that suggestion', async ({ page }) => {
  const saved = { ...revision, status: 'Draft', draft: { ...revision.draft, proposed: ['garage', 'retail'] } };
  const edits: unknown[] = [];
  await page.route('**/v1/session', route => route.fulfill({ json: manager }));
  await page.route('**' + path, route => {
    if (route.request().method() === 'PUT') {
      edits.push(route.request().postDataJSON().draft.proposed);
      return route.fulfill({ json: { id: revision.id } });
    }
    return route.fulfill({ json: { revision: saved, issues: [], operation: null } });
  });
  await page.route('**' + path + '/impact', route => route.fulfill({
    json: { asOf: revision.observed, rows: [
      { applicationId: 'retail', current: 1, eligible: true, enabled: true },
      { applicationId: 'garage', current: 3, eligible: false, enabled: false },
    ] },
  }));
  await page.goto('/templates?revision=' + revision.id);
  await page.locator('#name').fill('Revised receipt');
  await expect(page.getByText(/Saving will remove unavailable applications from suggestions \(garage\)/)).toBeVisible();
  expect(edits).toEqual([]);
  await page.locator('#save').click();
  await expect(page.getByText(/Draft saved/)).toBeVisible();
  expect(edits).toEqual([['retail']]);
});
