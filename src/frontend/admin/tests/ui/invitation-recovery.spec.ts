import { expect, test } from './fixtures';

const bootstrap = {
  accountPortal: 'https://accounts.test', environment: 'simulation', csrf: 'anon',
  localInbox: 'http://127.0.0.1:8125', resumeInvitation: true,
};

for (const outcome of ['enrollment', 'unavailable', 'retry']) {
  test('leaving a resumed invitation clears the retry after ' + outcome, async ({ page }) => {
    await page.addInitScript(() => {
      sessionStorage.setItem('mb.identity.tab', 'original-tab');
      sessionStorage.setItem('mb.identity.join', '1');
    });
    await page.route('**/auth/start', route => route.fulfill({ json: bootstrap }));
    await page.route('**/v1/session', route => route.fulfill({ status: 401 }));
    await page.route('**/auth/identity/complete', route => route.fulfill(outcome === 'retry'
      ? { json: { outcome, returnPage: '/join' } } : { status: 503 }));
    await page.goto('/sign-in?' + (outcome === 'enrollment' ? 'error=mfa_enrollment' : 'complete=1'));
    const retry = page.getByRole('button', { name: 'Retry with Sankrav Account' });
    await expect(retry).toBeVisible();
    await expect(page).toHaveURL('/join');
    if (outcome !== 'enrollment') await expect(page.getByText(/Sign-in is temporarily unavailable/)).toBeVisible();
    await page.evaluate(() => {
      history.pushState(null, '', '/sign-in');
      window.dispatchEvent(new PopStateEvent('popstate'));
    });
    await expect(page.getByRole('heading', { name: 'Sign in to Sankrav Messages' })).toBeVisible();
    await expect(retry).toHaveCount(0);
    await expect(page.getByText(/Sign-in is temporarily unavailable/)).toHaveCount(0);
    expect(await page.evaluate(() => [sessionStorage.getItem('mb.identity.join'), sessionStorage.getItem('mb.identity.tab')]))
      .toEqual([null, null]);
    await page.goBack();
    await expect(page.getByText(/Reopen your latest private/)).toBeVisible();
    await expect(retry).toHaveCount(0);
  });
}
