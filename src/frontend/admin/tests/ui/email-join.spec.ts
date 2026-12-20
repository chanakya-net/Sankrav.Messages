import { captureAccess, expect, id, session, test } from './fixtures';

const credential = id + '.' + 'K'.repeat(43) + '.mail';
const url = '/join#' + credential;
const bootstrap = {
  accountPortal: 'https://accounts.test', environment: 'simulation', csrf: 'anon',
  localInbox: 'http://127.0.0.1:8125', resumeInvitation: true,
};

test('email link supports account setup in separate tabs and same-tab MFA recovery without a code', async ({ page }, info) => {
  let signedIn = false;
  let starts = 0;
  let digest = '';
  await page.route('**/v1/session', route => route.fulfill(signedIn
    ? { json: { ...session, role: 'TemplateManager' } } : { status: 401 }));
  await page.route('**/auth/start', route => route.fulfill({ json: { ...bootstrap, resumeInvitation: starts > 0 } }));
  await page.route('**/auth/identity/start', route => {
    const request = route.request();
    const body = request.postDataJSON();
    expect(body.returnPage).toBe('/join');
    expect(body.forceFresh).toBe(true);
    expect(request.headers()['x-messaging-invitation']).toBe(starts === 0 ? credential : 'resume');
    if (starts === 0) digest = body.tabDigest;
    expect(body.tabDigest).toBe(digest);
    starts++;
    return route.fulfill({ json: { navigationUrl: 'https://accounts.test/connect/authorize?state=simulation' } });
  });
  await page.route('https://accounts.test/connect/authorize?*', route => {
    expect(route.request().headers()['x-messaging-invitation']).toBeUndefined();
    const redirect = starts === 1 ? 'error=mfa_enrollment' : 'complete=1';
    return route.fulfill({ contentType: 'text/html',
      body: '<!doctype html><meta http-equiv="refresh" content="0; url=https://admin.test/sign-in?' + redirect + '">' });
  });
  await page.route('**/auth/identity/complete', route => {
    signedIn = true;
    return route.fulfill({ json: { outcome: 'authenticated', returnPage: '/templates' } });
  });
  await page.goto(url);
  await expect(page).toHaveURL('/join');
  await expect(page.getByLabel('Activation code')).toHaveCount(0);
  await expect(page.getByRole('link', { name: 'Create a Sankrav Account' })).toBeVisible();
  await captureAccess(page, info, 'join');
  const create = page.getByRole('link', { name: 'Create a Sankrav Account' });
  await expect(create).toHaveAttribute('href', 'https://accounts.test/Account/Create');
  await expect(create).toHaveAttribute('target', '_blank');
  await expect(create).toHaveAttribute('rel', 'noopener noreferrer');
  await expect(page.getByRole('link', { name: 'Open Mailpit' })).toHaveAttribute('href', 'http://127.0.0.1:8125/');
  await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange')));
  expect(starts).toBe(0);
  await page.getByRole('button', { name: /Accept and continue/ }).click();
  const retry = page.getByRole('button', { name: 'Retry with Sankrav Account' });
  await expect(retry).toBeVisible();
  await expect(page.getByRole('link', { name: 'Set up an authenticator' }))
    .toHaveAttribute('href', 'https://accounts.test/Account/Security');
  const saved = await page.evaluate(() => JSON.stringify([localStorage, sessionStorage, history.state, document.body.innerHTML]));
  expect(saved).not.toContain(credential);
  expect(starts).toBe(1);
  await retry.click();
  await expect(page.locator('#new')).toBeVisible();
  expect(starts).toBe(2);
  expect(await page.evaluate(() => sessionStorage.getItem('mb.identity.tab'))).toBeNull();
});

test('ordinary sign-in ignores existing invitation cookies and stale tab setup', async ({ page }) => {
  await page.addInitScript(() => {
    sessionStorage.setItem('mb.identity.tab', 'old');
    sessionStorage.setItem('mb.identity.join', '1');
  });
  await page.route('**/auth/start', route => route.fulfill({ json: bootstrap }));
  await page.route('**/v1/session', route => route.fulfill({ status: 401 }));
  await page.route('**/auth/identity/start', route => {
    expect(route.request().headers()['x-messaging-invitation']).toBeUndefined();
    expect(route.request().postDataJSON().returnPage).toBe('/templates');
    return route.fulfill({ status: 503, json: { error: 'Retry later' } });
  });
  await page.goto('/sign-in');
  await page.getByRole('button', { name: 'Continue with Sankrav Account', exact: true }).click();
  await expect(page.getByRole('alert')).toContainText('Retry later');
});

test('same-tab resume is explicit, restricted to a valid callback or a bare join, and cannot use an invalid link', async ({ page }) => {
  await page.addInitScript(() => {
    sessionStorage.setItem('mb.identity.tab', 'existing-tab');
    sessionStorage.setItem('mb.identity.join', '1');
  });
  await page.route('**/auth/start', route => route.fulfill({ json: bootstrap }));
  await page.route('**/v1/session', route => route.fulfill({ status: 401 }));
  await page.route('**/auth/identity/complete', route => route.fulfill({ status: 503 }));
  const retry = page.getByRole('button', { name: 'Retry with Sankrav Account' });
  await page.goto('/join');
  await expect(retry).toBeVisible();
  await page.goto('/join#invalid');
  await expect(page.getByText(/Reopen your latest private/)).toBeVisible();
  await expect(retry).toHaveCount(0);
  await page.goto('/sign-in?complete=1');
  await expect(retry).toBeVisible();
});
