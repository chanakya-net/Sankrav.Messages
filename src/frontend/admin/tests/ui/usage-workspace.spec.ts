import { expect, id, test } from './fixtures';

const createdAt = '2026-12-24T10:34:42Z';
const metadata = { generation: 0, stale: true, snapshot: '', asOf: createdAt, filters: { from: '2026-12-01', to: '2026-12-31' } };
const row = { id, applicationId: 'sankrav-garage', tenantId: '', templateRevision: 'garage_intake_form:2',
  messageId: id, createdAt, state: 'Rejected', processing: 'Rejected', attempts: 1 };

test('unpublished reports lead to independent delivery filters and a readable stale rejection', async ({ page }, info) => {
  if (info.project.name === 'mobile') await page.setViewportSize({ width: 390, height: 844 });
  const capture = async (name: string) => {
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    if (process.env['MB_TIMELINE_EVIDENCE']) {
      await page.evaluate(async () => {
        await document.fonts.ready;
      });
      await page.screenshot({ path: '.ui-audit/' + name + '-' + info.project.name + '.png', scale: 'css' });
    }
  };
  const queries: string[] = [];
  let reports = 0;
  page.on('request', request => {
    if (/\/v1\/(usage|messages)\?/.test(request.url())) reports++;
  });
  for (const endpoint of ['usage', 'messages']) {
    await page.route('**/v1/' + endpoint + '?*', r => r.fulfill({ json: { rows: [], metadata } }));
  }
  await page.route('**/v1/deliveries?*', r => {
    queries.push(r.request().url());
    const rows = [row, ...Array.from({ length: 7 }, (_, i) => ({ ...row, id: id.slice(0, -1) + (i + 2),
      messageId: id.slice(0, -1) + (i + 2), templateRevision: 'garage_document_ready:1', state: 'Accepted', processing: 'Completed' }))];
    return r.fulfill({ json: { rows, issues: [], asOf: createdAt } });
  });
  await page.route('**/v1/deliveries/' + id, r => r.fulfill({ json: {
    ...row, locale: 'en-US', policy: 'MetaTest', destination: '••••0000', expiresAt: createdAt, callbacks: false,
    projected: true, reason: 'WhatsApp.Rejected', facts: [], audit: [], links: [],
    attempts: [{ number: 1, startedAt: createdAt, result: 'Rejected', errorCode: 'WhatsApp.Rejected', providerCode: 132018 }],
  } }));
  await page.route('**/v1/deliveries/*/preview', r => r.fulfill({ json: { previewId: id, expires: createdAt,
    blocker: 'Request expired.', decision: { current: 'Rejected', proposed: 'Rejected', attempts: 1, facts: 0,
      explanation: 'No verified provider receipt or callback.' } } }));
  await page.clock.install();
  await page.goto('/usage');
  await expect(page.getByText('Awaiting first report')).toBeVisible();
  await expect(page.getByLabel('Through')).toHaveValue(metadata.filters.to);
  await capture('usage');
  const initialReports = reports;
  await page.getByRole('button', { name: 'View delivery history' }).click();
  await expect(page.getByRole('heading', { name: 'Delivery history' })).toBeVisible();
  await expect(page.getByText('Awaiting first report')).toBeHidden();
  await expect(page.getByRole('button', { name: 'View timeline' })).toHaveCount(8);
  await capture('delivery');
  await page.getByRole('button', { name: 'More filters' }).click();
  await page.locator('.delivery-fields input[name=merchant]').fill('workshop');
  await page.getByRole('button', { name: 'Apply filters' }).click();
  await expect.poll(() => queries.at(-1)).toContain('merchant=workshop');
  await page.getByRole('button', { name: /More filters/ }).click();
  await expect(page.getByRole('button', { name: 'More filters (1)' })).toBeVisible();
  await page.locator('#delivery-' + id).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByText('Preview recovery').click();
  await expect(dialog.getByText(/Status unchanged/)).toBeVisible();
  await page.clock.fastForward(46000);
  expect(reports).toBe(initialReports);
  const warning = dialog.getByRole('alert');
  await expect(warning).toContainText('cancel the review');
  await warning.scrollIntoViewIfNeeded();
  const gap = await dialog.evaluate(el => (el.querySelector('.identity')?.getBoundingClientRect().top ?? 0)
    - (el.querySelector('.timeline-warning')?.getBoundingClientRect().bottom ?? Infinity));
  expect(gap).toBeGreaterThanOrEqual(12);
  await capture('rejected');
  await page.keyboard.press('Escape');
  await page.getByRole('button', { name: 'Usage report' }).click();
  await expect(page.getByText('Awaiting first report')).toBeVisible();
});

test('published usage shows totals, activity and message records together', async ({ page }, info) => {
  const published = { ...metadata, generation: 7, stale: false, snapshot: 'published' };
  const message = { day: '2026-12-24', application: 'garage', tenant: 'market', revision: 'garage_document_ready:1',
    market: 'IN', requested: 1, accepted: 1, sent: 1, delivered: 1, read: 0, failed: 0, blocked: 0,
    suppressed: 0, unknown: 0, pending: 0, retries: 0, unpriced: 0, estimate: '1', settled: '1', held: '0',
    dispatch: id, correlation: 'document-17', processing: 'Completed', status: 'Delivered', submitted: createdAt };
  for (const endpoint of ['usage', 'messages']) {
    await page.route('**/v1/' + endpoint + '?*', r => r.fulfill({ json: { rows: [message], metadata: published } }));
  }
  await page.goto('/usage');
  await expect(page.getByLabel('Activity totals')).toContainText('Delivered1');
  await expect(page.locator('mb-daily-activity-chart canvas')).toBeVisible();
  await expect(page.getByRole('button', { name: 'document-17' })).toBeVisible();
  if (process.env['MB_TIMELINE_EVIDENCE']) {
    await page.screenshot({ path: '.ui-audit/report-' + info.project.name + '.png', scale: 'css' });
  }
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBeTruthy();
});

test('switching views waits for protected requests to finish', async ({ page }) => {
  let release = () => {};
  const gate = new Promise<void>(resolve => {
    release = resolve;
  });
  await page.route('**/v1/deliveries?*', async route => {
    await gate;
    await route.fulfill({ json: { rows: [], issues: [], asOf: createdAt } });
  });
  await page.goto('/usage');
  await page.getByRole('button', { name: 'View delivery history' }).click();
  const report = page.getByRole('button', { name: 'Usage report' });
  try {
    await expect(report).toBeDisabled();
  } finally {
    release();
  }
  await expect(report).toBeEnabled();
  await report.click();
  await expect(page.getByRole('button', { name: 'View delivery history' })).toBeVisible();
});
