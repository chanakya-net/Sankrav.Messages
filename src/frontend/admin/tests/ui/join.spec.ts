import { createHash } from 'node:crypto';
import { captureAccess, expect, id, session, test } from './fixtures';

const handoff = 'H'.repeat(350);
const link = '/join#' + handoff;

test('Identity handoff starts one new SDK transaction and reaches Templates without another prompt', async ({ page }) => {
  let starts = 0;
  let digest = '';
  await page.route('**/v1/session', route => route.fulfill({ json: { ...session, login: 'ravi', role: 'TemplateManager' } }));
  await page.route('**/v1/session', route => route.fulfill({ status: 401 }), { times: 1 });
  await page.route('**/auth/identity/invitation', route => {
    starts++;
    const request = route.request();
    expect(request.method()).toBe('POST');
    expect(request.headers()['x-csrf']).toBe('anonymous');
    expect(request.postDataJSON()).toEqual({ tabDigest: expect.stringMatching(/^[A-Za-z0-9_-]{43}$/), handoff });
    digest = request.postDataJSON().tabDigest;
    return route.fulfill({ json: { navigationUrl: 'https://accounts.test/connect/authorize?state=synthetic' } });
  });
  await page.route('https://accounts.test/connect/authorize?*', route => {
    expect(route.request().headers()['x-messaging-invitation']).toBeUndefined();
    expect(route.request().url()).not.toContain(handoff);
    return route.fulfill({
      contentType: 'text/html',
      body: '<!doctype html><meta http-equiv="refresh" content="0; url=https://admin.test/sign-in?complete=1">',
    });
  });
  await page.route('**/auth/identity/complete', route => {
    const body = route.request().postDataJSON();
    expect(Object.keys(body)).toEqual(['tabSecret']);
    expect(createHash('sha256').update(body.tabSecret).digest('base64url')).toBe(digest);
    return route.fulfill({ json: { outcome: 'authenticated', returnPage: '/templates' } });
  });
  await page.goto(link);
  await expect(page.locator('#new')).toBeVisible();
  await expect(page.locator('header')).toContainText('Template Manager');
  await expect(page).toHaveURL('/templates');
  expect(starts).toBe(1);
  expect(await page.evaluate(() => sessionStorage.getItem('mb.identity.tab'))).toBeNull();
});

test('an existing operator session must switch explicitly and never consumes the handoff', async ({ page }) => {
  await page.goto(link);
  await expect(page.getByRole('heading', { name: /Already signed in/ })).toBeVisible();
  await expect(page.getByRole('button', { name: /Sign out to switch accounts/ })).toBeVisible();
  await expect(page).toHaveURL('/join');
  await page.route('**/v1/session', route => route.fulfill({ status: 401 }));
  await page.reload();
  await expect(page.getByText(/Reopen the latest invitation email/)).toBeVisible();
});

test('an invalid or retired invitation format never initiates authorization', async ({ page }) => {
  await page.route('**/v1/session', route => route.fulfill({ status: 401 }));
  for (const fragment of ['', id + '.' + 'A'.repeat(43), id + '.' + 'A'.repeat(43) + '.mail', 'H'.repeat(1025)]) {
    await page.goto('/join#' + fragment);
    await expect(page).toHaveURL(/\/join#?$/);
    await expect(page.getByText(/Reopen the latest invitation email/)).toBeVisible();
    await expect(page.locator('input')).toHaveCount(0);
  }
});

test('a disabled previous session can continue from Identity without exposing the handoff', async ({ page }, info) => {
  await page.route('**/v1/session', route => route.fulfill({ status: 403, json: { error: 'Account disabled' } }));
  let release!: () => void;
  const response = new Promise<void>(resolve => {
    release = resolve;
  });
  await page.route('**/auth/identity/invitation', async route => {
    await response;
    await route.fulfill({ status: 429, json: { error: 'private details' } });
  });
  const waiting = page.waitForRequest('**/auth/identity/invitation');
  await page.goto(link);
  await waiting;
  await expect(page).toHaveURL('/join');
  await expect(page.getByRole('heading', { name: 'Joining Sankrav Messaging' })).toBeVisible();
  await expect(page.locator('input')).toHaveCount(0);
  await captureAccess(page, info, 'join');
  const saved = await page.evaluate(() => JSON.stringify([localStorage, sessionStorage, history.state, document.body.innerHTML]));
  expect(saved).not.toContain(handoff);
  release();
  await expect(page.getByRole('alert')).toContainText('Too many attempts');
  await expect(page.locator('body')).not.toContainText('private details');
  await expect(page.getByRole('link', { name: 'Sign in to Sankrav Messaging' })).toBeVisible();
  expect(await page.evaluate(() => sessionStorage.getItem('mb.identity.tab'))).toBeNull();
});
