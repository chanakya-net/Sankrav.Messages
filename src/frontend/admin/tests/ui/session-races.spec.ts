import { expect, session, test } from './fixtures';

test('an abandoned completion token is removed on ordinary navigation', async ({ page }) => {
  await page.addInitScript(() => sessionStorage.setItem('mb.identity.tab', 'obsolete-secret'));
  await page.goto('/templates');
  await expect(page.getByRole('heading', { name: 'Templates' })).toBeVisible();
  expect(await page.evaluate(() => sessionStorage.getItem('mb.identity.tab'))).toBeNull();
});

test('an authorization URL on an unapproved origin is rejected before leaving the dashboard', async ({ page }) => {
  await page.route('**/v1/session', route => route.fulfill({ status: 401 }), { times: 1 });
  await page.route('**/auth/identity/start', route => route.fulfill({
    json: { navigationUrl: 'https://other.test/connect/authorize' },
  }));
  await page.goto('/sign-in');
  await page.getByRole('button', { name: 'Continue with Sankrav Account' }).click();
  await expect(page.getByRole('alert')).toContainText('Sign-in address is invalid');
  await expect(page).toHaveURL('/sign-in');
  expect(await page.evaluate(() => sessionStorage.getItem('mb.identity.tab'))).toBeNull();
});

test('verification loss closes a pending irreversible confirmation and refuses the send', async ({ page }) => {
  const meta = {
    ...session, login: 'operator', sessionId: 'fixture-session', expires: 'later', scope: 'metatest:MetaTest:12345',
    locales: ['en-IN'], simulation: false, testRecipient: '••••0123', csrf: 'fixture-token',
    freshMinutes: 60, maxBytes: 1024, accountPortal: 'https://accounts.test',
  };
  let unavailable = false;
  let sent = 0;
  await page.route('**/v1/session', route => route.fulfill(unavailable
    ? { status: 503, json: { error: 'Identity verification unavailable.', accessUnavailable: true } }
    : { json: meta }));
  await page.route('**/v1/test-messages', route => {
    sent++;
    return route.fulfill({ status: 202, json: { state: 'Queued' } });
  });
  await page.goto('/templates');
  await page.getByRole('button', { name: 'Send Test Message', exact: true }).click();
  await expect(page.getByRole('dialog')).toBeVisible();
  unavailable = true;
  await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange')));
  await expect(page.getByRole('dialog')).toHaveCount(0);
  await expect(page.getByRole('alert')).toContainText('temporarily unavailable');
  expect(sent).toBe(0);
  unavailable = false;
  await page.getByRole('button', { name: 'Reload saved state' }).click();
  await expect(page.getByRole('button', { name: 'Send Test Message', exact: true })).toBeVisible();
  expect(sent).toBe(0);
});
