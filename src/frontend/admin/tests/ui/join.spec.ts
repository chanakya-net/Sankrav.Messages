import { captureAccess, expect, id, session, test } from './fixtures';

const credential = id + '.' + 'S'.repeat(43);
const link = '/join#' + credential;
const code = 'ABCDEFGH2345';

test('joining strips the fragment, sends credentials only to Messaging and completes with no approval', async ({ page }, info) => {
  let starts = 0;
  await page.route('**/v1/session', route => route.fulfill({ json: { ...session, login: 'ravi', role: 'TemplateManager' } }));
  await page.route('**/v1/session', route => route.fulfill({ status: 401 }), { times: 1 });
  await page.route('**/auth/identity/start', route => {
    starts++;
    const request = route.request();
    expect(request.headers()['x-messaging-invitation']).toBe(credential + '.' + code);
    expect(request.headers()['x-csrf']).toBe('anonymous');
    expect(request.postDataJSON()).toEqual({ tabDigest: expect.stringMatching(/^[A-Za-z0-9_-]{43}$/), forceFresh: true,
       returnPage: '/join' });
    return route.fulfill({ json: { navigationUrl: 'https://accounts.test/connect/authorize?state=synthetic' } });
  });
  await page.route('https://accounts.test/connect/authorize?*', route => {
    expect(route.request().headers()['x-messaging-invitation']).toBeUndefined();
    return route.fulfill({
      contentType: 'text/html',
      body: '<!doctype html><meta http-equiv="refresh" content="0; url=https://admin.test/sign-in?complete=1">',
    });
  });
  await page.route('**/auth/identity/complete', route => route.fulfill({ json: { outcome: 'authenticated', returnPage: '/templates' } }));
  await page.goto(link);
  await expect(page).toHaveURL('/join');
  await expect(page.getByLabel('Activation code')).toBeVisible();
  await captureAccess(page, info, 'legacy-join');
  const input = page.getByLabel('Activation code');
  await input.fill(code + 'X');
  await expect(input).toHaveValue(code + 'X');
  expect(await input.evaluate(el => el.matches(':invalid'))).toBe(true);
  await input.fill('   ' + code.toLowerCase() + '   ');
  expect(starts).toBe(0);
  expect(await page.evaluate(() => JSON.stringify([localStorage, sessionStorage, history.state]))).not.toContain(credential);
  await page.keyboard.press('Enter');
  await expect(page.locator('#new')).toBeVisible();
  await expect(page.locator('header')).toContainText('Template Manager');
  await expect(page).toHaveURL('/templates');
  expect(starts).toBe(1);
});

test('active sessions must switch accounts and an anonymous reload cannot recover the secret', async ({ page }) => {
  await page.goto(link);
  await expect(page.getByRole('heading', { name: /Already signed in/ })).toBeVisible();
  await expect(page.getByLabel('Activation code')).toHaveCount(0);
  await page.route('**/v1/session', route => route.fulfill({ status: 401 }));
  await page.reload();
  await expect(page.getByText(/Reopen your latest private/)).toBeVisible();
  await expect(page.getByLabel('Activation code')).toHaveCount(0);
});

test('a disabled prior session can start an invitation signed out', async ({ page }) => {
  await page.route('**/v1/session', route => route.fulfill({ status: 403, json: { error: 'Account disabled' } }));
  await page.goto(link);
  await expect(page.getByLabel('Activation code')).toBeVisible();
  await expect(page).toHaveURL('/join');
});

test('a throttled invitation shows safe retry guidance', async ({ page }) => {
  await page.route('**/v1/session', route => route.fulfill({ status: 401 }));
  await page.route('**/auth/identity/start', route => route.fulfill({ status: 429, json: { error: 'raw fixture details' } }));
  await page.goto(link);
  await page.getByLabel('Activation code').fill(code);
  await page.getByRole('button', { name: /Accept and continue/ }).click();
  await expect(page.getByRole('alert')).toContainText('Wait 15 minutes');
  await expect(page.locator('body')).not.toContainText('raw fixture details');
  await expect(page.getByLabel('Activation code')).toHaveCount(0);
  await page.goto(link);
  await expect(page).toHaveURL('/join');
  await expect(page.getByLabel('Activation code')).toHaveValue('');
});

test('provisioning explains normal sign-in recovery without an approval reference', async ({ page }) => {
  await page.addInitScript(() => sessionStorage.setItem('mb.identity.tab', 'synthetic'));
  await page.route('**/auth/identity/complete', route => route.fulfill({ json: { outcome: 'provisioning', returnPage: '/join' } }));
  await page.goto('/sign-in?complete=1');
  await expect(page.getByText(/Finishing account setup/)).toBeVisible();
  await expect(page.getByRole('button', { name: 'Continue with Sankrav Account' })).toBeEnabled();
  await expect(page.locator('body')).not.toContainText(/approv|reference/i);
});
