import { expect, id, path, revision, test } from './fixtures';

test('publishing confirms beside the buttons, clears the selection and skips current applications', async ({ page }, info) => {
  let published = false;
  const requests: string[] = [];
  const proposed = { ...revision, draft: { ...revision.draft, proposed: ['metatest'] } };
  await page.route('**' + path, route => route.fulfill({ json: { revision: proposed, operation: null, issues: [] } }));
  await page.route('**' + path + '/impact', route => route.fulfill({ json: {
    asOf: revision.observed, usage: [], rows: [
      { applicationId: 'metatest', current: null, waiting: 0, grant: null },
      { applicationId: 'retail', current: 2, waiting: 0, grant: { version: 1, current: id } },
      { applicationId: 'sankrav-garage', current: published ? 2 : null, waiting: 0,
        grant: published ? { version: 1, current: id } : null },
    ],
  } }));
  await page.route('**/v1/applications/*/template-grants/**', route => {
    requests.push(new URL(route.request().url()).pathname.split('/')[3]);
    published = true;
    return route.fulfill({ json: { version: 1, current: id } });
  });
  await page.goto('/templates?revision=' + id);
  const access = page.locator('.access-panel');
  const box = (name: string) => access.getByRole('checkbox', { name: new RegExp(name) });
  await expect(box('metatest')).toBeChecked();
  await box('metatest').uncheck();
  await page.locator('#publish').click();
  await expect(page.locator('#access-feedback')).toHaveText('Provide a reason.');
  await page.locator('#reason').fill('Garage rollout');
  await page.locator('#publish').click();
  await expect(page.locator('#access-feedback')).toHaveText('Select at least one application.');

  await box('retail').check();
  await expect(page.locator('#access-feedback')).toHaveCount(0);
  await expect(page.locator('#publish')).toBeDisabled();
  await expect(page.locator('#publish-hint')).toContainText('Already using v2: retail. There is nothing to publish.');
  await box('sankrav-garage').check();
  await expect(page.locator('#publish')).toBeEnabled();
  await expect(page.locator('#publish-hint')).toContainText('Publishing skips this application.');
  if (process.env['MB_APP_PREVIEW']) {
    await access.screenshot({ path: '.ui-audit/publish-hint-' + info.project.name + '.png', scale: 'css' });
  }

  await page.locator('#publish').click();
  await page.getByRole('dialog').getByText('Publish', { exact: true }).click();
  await expect(page.locator('#access-feedback')).toHaveText('v2 published to sankrav-garage.');
  await expect(page.locator('#access-feedback')).toBeInViewport();
  await expect(access).toContainText('0 of 3 selected');
  expect(requests).toEqual(['sankrav-garage']);
  if (process.env['MB_APP_PREVIEW']) {
    await page.screenshot({ path: '.ui-audit/publish-done-' + info.project.name + '.png', scale: 'css' });
  }
});

test('only proposed applications that need the revision are preselected', async ({ page }) => {
  const rows = [
    { applicationId: 'current', current: 2, waiting: 0, grant: { version: 1, current: id } },
    { applicationId: 'older', current: 1, waiting: 0, grant: { version: 1, current: 'older' } },
    { applicationId: 'queued', current: 1, waiting: 0, grant: { version: 1, current: 'older', scheduled: id } },
    { applicationId: 'upgrading', current: 2, waiting: 0, grant: { version: 1, current: id, scheduled: 'newer' } },
    { applicationId: 'waiting', current: 1, waiting: 0, grant: { version: 1, current: 'older', scheduled: 'newer' } },
  ];
  const proposed = { ...revision, draft: { ...revision.draft, proposed: rows.map(row => row.applicationId) } };
  await page.route('**' + path, route => route.fulfill({ json: { revision: proposed, operation: null, issues: [] } }));
  await page.route('**' + path + '/impact', route => route.fulfill({ json: { asOf: revision.observed, usage: [], rows } }));
  await page.route('**/v1/applications/current/template-grants/**', route => route.fulfill({ json: { version: 2, current: null } }));
  await page.goto('/templates?revision=' + id);
  const access = page.locator('.access-panel');
  const box = (name: string) => access.getByRole('checkbox', { name: new RegExp('^' + name) });
  await expect(access).toContainText('1 of 5 selected');
  await expect(box('older')).toBeChecked();
  await box('older').uncheck();

  // An explicit tick can still replace a pending schedule.
  await box('upgrading').check();
  await expect(page.locator('#publish')).toBeEnabled();
  await expect(page.locator('#publish-hint')).toHaveCount(0);
  await box('upgrading').uncheck();

  await box('current').check();
  await expect(page.locator('#publish')).toBeDisabled();
  await page.locator('#reason').fill('End of trial');
  await page.locator('#withdraw').click();
  await page.getByRole('dialog').getByText('Withdraw', { exact: true }).click();
  await expect(page.locator('#access-feedback')).toHaveText('Access withdrawn for current.');
  await expect(access).toContainText('0 of 5 selected');
});

test('unsaved edits block access changes beside the buttons', async ({ page }) => {
  const data = { revision: { ...revision, status: 'Draft' }, issues: [], operation: null };
  await page.route('**' + path, route => route.fulfill({ json: data }));
  await page.goto('/templates?revision=' + id);
  await page.locator('#body').fill('Thank you for your payment');
  await page.locator('#reason').fill('Test stop');
  await page.locator('#retire').click();
  await expect(page.locator('#access-feedback')).toHaveText('Save your edits first.');
  await expect(page.getByRole('dialog')).toHaveCount(0);
});
