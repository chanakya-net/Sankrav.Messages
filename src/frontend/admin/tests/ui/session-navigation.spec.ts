import { expect, session, test } from './fixtures';

const link = '/join#' + 'H'.repeat(200);

for (const role of ['Admin', 'TemplateManager']) {
  test('first authenticated frame targets People for ' + role + ' and never loads Templates', async ({ page }) => {
    const paths: string[] = [];
    page.on('request', request => paths.push(new URL(request.url()).pathname));
    await page.addInitScript(() => sessionStorage.setItem('mb.identity.tab', 'synthetic'));
    await page.route('**/auth/identity/complete', route => route.fulfill({ json: { outcome: 'authenticated', returnPage: '/people' } }));
    await page.route('**/v1/session', route => route.fulfill({ json: { ...session, role } }));
    await page.route('**/v1/team', route => route.fulfill({ json: { items: [], issuanceEnabled: true } }));
    await page.goto('/sign-in?complete=1');
    if (role === 'Admin') {
      await expect(page.getByRole('button', { name: 'Invite Template Manager' })).toBeVisible();
    } else {
      await expect(page.getByRole('heading', { name: 'Access restricted' })).toBeVisible();
      expect(paths).not.toContain('/v1/team');
    }
    await expect(page).toHaveURL('/people');
    expect(paths).not.toContain('/v1/templates');
  });
}

test('same-document sign-in and invitation history never recover an abandoned credential', async ({ page }) => {
  await page.route('**/v1/session', route => route.fulfill({ status: 401 }));
  await page.goto('/join');
  await expect(page.getByText(/Reopen the latest invitation email/)).toBeVisible();
  await page.evaluate(() => {
    history.pushState({}, '', '/sign-in');
    window.dispatchEvent(new PopStateEvent('popstate'));
  });
  await expect(page.getByRole('heading', { name: 'Sign in to Sankrav Messages' })).toBeVisible();
  await page.goBack();
  await expect(page.getByText(/Reopen the latest invitation email/)).toBeVisible();
  await expect(page.getByLabel('Activation code')).toHaveCount(0);
});

test('a new invitation during session bootstrap restarts the landing page with the new credential', async ({ page }) => {
  let release!: () => void;
  const response = new Promise<void>(resolve => {
    release = resolve;
  });
  let requests = 0;
  await page.route('**/v1/session', async route => {
    if (++requests === 1) await response;
    await route.fulfill({ status: 401 });
  });
  const waiting = page.waitForRequest('**/v1/session');
  await page.goto('/join');
  await waiting;
  await page.route('**/auth/identity/invitation', route => {
    expect(route.request().postDataJSON().handoff).toBe(link.slice(6));
    return route.fulfill({ status: 400 });
  });
  await page.goto(link);
  await expect(page.getByRole('alert')).toContainText('Invitation unavailable');
  release();
  expect(requests).toBe(2);
  await expect(page).toHaveURL('/join');
});

test('pagehide before bootstrap removes the invitation before a persisted pageshow', async ({ page }) => {
  await page.route('**/v1/session', route => route.fulfill({ status: 401 }));
  let release!: () => void;
  const response = new Promise<void>(resolve => {
    release = resolve;
  });
  await page.route('**/v1/session', async route => {
    await response;
    await route.fulfill({ status: 401 });
  }, { times: 1 });
  const waiting = page.waitForRequest('**/v1/session');
  await page.goto(link);
  await waiting;
  await page.evaluate(() => {
    window.dispatchEvent(new PageTransitionEvent('pagehide', { persisted: true }));
    window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }));
  });
  release();
  await expect(page.getByText(/Reopen the latest invitation email/)).toBeVisible();
  await expect(page.getByLabel('Activation code')).toHaveCount(0);
});
