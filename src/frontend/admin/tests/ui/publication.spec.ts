import { expect, id, path, revision, session, test } from './fixtures';

test('partial publication retries only the failed product and preserves the scheduled time', async ({ page }) => {
  const requests: string[] = [];
  await page.route('**/v1/applications/*/template-grants/**', async route => {
    const request = route.request();
    const app = new URL(request.url()).pathname.split('/')[3];
    requests.push(app);
    expect(request.method()).toBe('PUT');
    expect(request.headers()['x-csrf']).toBe(session.csrf);
    expect(request.postDataJSON()).toMatchObject({ revision: id, action: 'Publish', effective: '2030-01-01T06:30:00.000Z' });
    if (requests.length === 2) return route.fulfill({ status: 409, json: { error: 'Conflict' } });
    await route.fulfill({ json: { version: 1, scheduled: id, effective: '2030-01-01T06:30:00Z' } });
  });
  await page.goto('/templates?revision=' + id);
  await page.locator('#publish').click();
  await expect(page.locator('#reason')).toBeFocused();
  await page.locator('#reason').fill('Scheduled test');
  await page.locator('#when').fill('2030-01-01T12:00');
  await page.locator('[name=app]').first().check();
  await page.locator('[name=app]').last().check();
  await page.locator('#publish').click();
  await page.getByRole('dialog').getByText('Publish', { exact: true }).click();
  await expect(page.getByRole('alert')).toContainText('Conflict');
  await expect(page.locator('[name=app]').first()).not.toBeChecked();
  await expect(page.locator('[name=app]').last()).toBeChecked();
  await page.locator('#publish').click();
  await page.getByRole('dialog').getByText('Publish', { exact: true }).click();
  await expect(page.getByText('Access changes saved.')).toBeVisible();
  await expect(page.locator('#access-feedback')).toHaveText(/^v2 scheduled for retail · .*2030/);
  expect(requests).toEqual(['garage', 'retail', 'retail']);
});

test('stale approval blocks publication and manual refresh restores eligibility', async ({ page }) => {
  const stale = { ...revision, observed: '2020-01-01T00:00:00Z' };
  await page.route('**' + path, route => route.fulfill({ json: { revision: stale, operation: null, issues: [] } }), { times: 1 });
  await page.route('**' + path + '/sync', route => route.fulfill({ status: 202 }));
  await page.goto('/templates?revision=' + id);
  await expect(page.locator('#publish')).toBeDisabled();
  await expect(page.locator('#review')).toContainText('Stale');
  await page.locator('#sync').click();
  await expect(page.locator('#publish')).toBeEnabled();
});

for (const action of ['Disable', 'Retire']) {
  test(action + ' requires confirmation and includes the saved version', async ({ page }) => {
    const endpoint = '**' + path + '/' + action.toLowerCase();
    await page.route(endpoint, route => route.fulfill({ status: 200 }));
    await page.goto('/templates?revision=' + id);
    await page.locator('#reason').fill('Test stop');
    await page.getByText(action + ' revision').click();
    await expect(page.getByRole('dialog')).toContainText('All pinned work');
    const request = page.waitForRequest(endpoint);
    await page.getByRole('dialog').getByText(action, { exact: true }).click();
    expect((await request).postDataJSON()).toEqual({ version: revision.version, reason: 'Test stop' });
    await expect(page.getByText('Access changes saved.')).toBeVisible();
    await expect(page.locator('#access-feedback')).toHaveText('Revision 2 ' + action.toLowerCase() + 'd.');
  });
}

test('withdrawal includes only selected products and ignores the publish date', async ({ page }) => {
  const endpoint = '**/v1/applications/retail/template-grants/receipt/en-IN';
  await page.route(endpoint, route => route.fulfill({ json: { version: 1 } }));
  await page.goto('/templates?revision=' + id);
  await page.locator('#reason').fill('End of trial');
  await page.locator('#when').fill('2030-01-01T12:00');
  await page.getByLabel(/retail ·/).check();
  await page.locator('#withdraw').click();
  await expect(page.getByRole('dialog')).toContainText('retail · Immediately');
  const request = page.waitForRequest(endpoint);
  await page.getByRole('dialog').getByText('Withdraw', { exact: true }).click();
  expect((await request).postDataJSON()).toMatchObject({ revision: id, action: 'Withdraw', effective: null });
  await expect(page.getByText('Access changes saved.')).toBeVisible();
});

test('publication stops all remaining work after a fresh-proof denial', async ({ page }) => {
  let grants = 0;
  const preparations: string[] = [];
  await page.route('**/v1/session/proofs', route => {
    const proof = route.request().postDataJSON();
    if (proof.target.includes('/template-grants/')) {
      preparations.push(proof.target);
      return route.fulfill({ status: 409, json: { error: 'ReauthenticationRequired' } });
    }
    return route.fulfill({ json: { grant: 'fixture-proof', expires: 'later' } });
  });
  await page.route('**/v1/applications/*/template-grants/**', route => {
    grants++;
    return route.fulfill({ json: { version: 1, current: id } });
  });
  await page.goto('/templates?revision=' + id);
  await page.locator('#publish').click();
  await page.locator('#reason').fill('Synthetic review');
  await page.locator('[name=app]').first().check();
  await page.locator('[name=app]').last().check();
  await page.locator('#publish').click();
  await page.getByRole('dialog').getByText('Publish', { exact: true }).click();
  await expect(page.getByRole('button', { name: 'Verify with Sankrav Account' })).toBeVisible();
  expect(preparations).toHaveLength(1);
  expect(grants).toBe(0);
});

test('access distinguishes current grants from selected applications', async ({ page }, info) => {
  await page.addInitScript(() => localStorage.setItem('sankrav.theme.v1', 'dark'));
  await page.route('**' + path + '/impact', route => route.fulfill({ json: {
    asOf: revision.observed, usage: [], rows: [
      { applicationId: 'metatest', current: null, waiting: 0 },
      { applicationId: 'sankrav-garage', current: 2, waiting: 0, grant: { current: id } },
    ],
  } }));
  await page.goto('/templates?revision=' + id);
  const access = page.locator('.access-panel');
  await expect(access).toContainText('Unpublished');
  await expect(access).toContainText('Using v2');
  await expect(access).toContainText('0 of 2 selected');
  await access.getByRole('checkbox', { name: /sankrav-garage/ }).check();
  await expect(access).toContainText('1 of 2 selected');
  if (process.env['MB_APP_PREVIEW']) {
    await access.screenshot({ path: '.ui-audit/access-' + info.project.name + '.png', scale: 'css' });
  }
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
  await access.getByRole('checkbox', { name: /sankrav-garage/ }).uncheck();
  await expect(access).toContainText('Using v2');
  await expect(access).toContainText('0 of 2 selected');
});
