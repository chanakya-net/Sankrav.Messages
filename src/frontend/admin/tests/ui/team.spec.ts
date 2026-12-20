import { captureAccess, expect, id, session, test } from './fixtures';

const expires = '2026-12-21T12:00:00Z';
const issued = { id, state: 'Open', version: 1, delivery: 'Queued', expires };
const member = {
  alias: 'ravi', kind: 'Member', id, state: 'Active', role: 'TemplateManager', version: 5,
  created: '2026-12-20T12:00:00Z', changed: '2026-12-20T12:00:00Z', creator: 'operator', actions: ['disable'],
};
const invitation = { ...member, kind: 'Invitation', alias: 'leela', state: 'Open', actions: ['replace', 'revoke'],
  delivery: 'Submitted', maskedEmail: 'l***@sankrav.test', expires };
const list = { items: [member, invitation], next: null, issuanceEnabled: true, localInbox: 'http://127.0.0.1:8125' };

test('people validates the email and submits with proof without exposing the private link', async ({ page }, info) => {
  const requests: unknown[] = [];
  await page.route('**/v1/team', route => {
    expect(route.request().headers()['x-operation-proof']).toBe('fixture-proof');
    return route.fulfill({ json: list });
  });
  await page.route('**/v1/team/invitations', route => {
    expect(route.request().headers()['x-operation-proof']).toBe('fixture-proof');
    requests.push(route.request().postDataJSON());
    return route.fulfill({ status: 201, json: issued });
  });
  await page.goto('/people');
  const invite = page.getByRole('button', { name: 'Invite Template Manager' });
  await expect(invite).toBeVisible();
  await expect(page.getByText('l***@sankrav.test')).toBeVisible();
  await captureAccess(page, info, 'admin');
  await expect(page.getByRole('link', { name: 'Open Mailpit' })).toHaveAttribute('href', 'http://127.0.0.1:8125/');
  await invite.click();
  const dialog = page.getByRole('dialog');
  await expect(dialog).toContainText('submit content to Meta');
  await expect(dialog).toContainText('one invitation email with a Join link and code');
  await expect(dialog).toContainText('must use this address');
  const alias = dialog.getByLabel('Operator alias');
  await alias.fill('system');
  const submit = dialog.getByRole('button', { name: 'Create invitation' });
  await submit.click();
  await expect(alias).toBeFocused();
  await expect(dialog.getByRole('alert')).toContainText('reserved');
  await alias.fill('dev');
  const email = dialog.getByLabel('Email address');
  await submit.click();
  await expect(email).toBeFocused();
  await email.fill('dev');
  await submit.click();
  await expect(dialog.getByRole('alert')).toContainText('Enter a complete email');
  await email.fill('dev@example.org');
  await submit.click();
  await expect(dialog.getByRole('alert')).toContainText('Use an @sankrav.test');
  await email.fill('dev@sankrav.test');
  const reason = dialog.getByLabel('Reason');
  await reason.fill('user@example.com');
  await submit.click();
  await expect(reason).toBeFocused();
  expect(requests).toHaveLength(0);
  await reason.fill('  Prepare templates ');
  await reason.press('Enter');
  await expect(dialog).toHaveCount(0);
  await expect(page.getByText(/Invitation created · Email queued/)).toBeVisible();
  expect(requests).toEqual([{ alias: 'dev', email: 'dev@sankrav.test', reason: 'Prepare templates' }]);
  await expect(page.getByLabel('Private link')).toHaveCount(0);
  await expect(page.getByLabel('Activation code')).toHaveCount(0);
  const saved = await page.evaluate(() => JSON.stringify([localStorage, sessionStorage, history.state, document.body.innerHTML]));
  expect(saved).not.toContain('dev@sankrav.test');
});

test('replacement delivers to the new email and distinguishes queued, failed and submitted', async ({ page }) => {
  const items = ['Queued', 'Submitted', 'Failed'].map((delivery, index) => ({
    ...invitation, alias: 'test-' + index, id: index ? id + index : id, delivery,
  }));
  await page.route('**/v1/team', route => route.fulfill({ json: { ...list, items, localInbox: null } }));
  await page.route('**/v1/team/invitations/' + id + '/replace', route => {
    expect(route.request().postDataJSON()).toEqual({ email: 'other@example.test', version: 5, reason: 'Correct address' });
    return route.fulfill({ status: 201, json: issued });
  });
  await page.goto('/people');
  await expect(page.getByText('Submitted to mail server')).toBeVisible();
  await expect(page.getByText('Email queued')).toBeVisible();
  await expect(page.getByText(/Email failed. Replace/)).toBeVisible();
  await expect(page.getByRole('link', { name: 'Open Mailpit' })).toHaveCount(0);
  await page.getByRole('button', { name: 'Replace invitation for test-0' }).click();
  await page.getByLabel('Email address').fill('other@example.test');
  await page.getByLabel('Reason').fill('Correct address');
  await page.getByRole('dialog').getByRole('button', { name: 'Replace invitation' }).click();
  await expect(page.getByText(/Invitation replaced · Email queued/)).toBeVisible();
});

test('disable targets the selected manager and updates access separately from the invitation state', async ({ page }) => {
  let disabled = false;
  await page.route('**/v1/team', route => route.fulfill({ json: disabled
    ? { ...list, items: [{ ...member, state: 'Disabled', actions: ['restore'] }, invitation] }
    : list }));
  await page.route('**/v1/team/managers/' + id + '/disable', route => {
    expect(route.request().headers()['x-operation-proof']).toBe('fixture-proof');
    expect(route.request().postDataJSON()).toEqual({ version: 5, reason: 'Staff change' });
    disabled = true;
    return route.fulfill({ json: { state: 'Disabled', id, version: 6 } });
  });
  await page.goto('/people');
  const button = page.getByRole('button', { name: 'Disable access for ravi' });
  await button.click();
  await expect(page.getByRole('dialog')).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(page.getByRole('dialog')).toHaveCount(0);
  await expect(button).toBeFocused();
  expect(disabled).toBe(false);
  await button.click();
  await page.getByLabel('Reason').fill('Staff change');
  await page.getByRole('dialog').getByRole('button', { name: 'Disable access' }).click();
  await expect(page.getByRole('button', { name: 'Restore access for ravi' })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Revoke invitation for leela' })).toBeVisible();
});

test('an account change discards invitation dialogs and team data immediately', async ({ page }) => {
  await page.route('**/v1/team', route => route.fulfill({ json: list }));
  await page.goto('/people');
  await page.getByRole('button', { name: 'Replace invitation for leela' }).click();
  await page.getByLabel('Email address').fill('private-email@sankrav.test');
  await page.route('**/v1/session', route => route.fulfill({
    json: { ...session, role: 'TemplateManager', accessVersion: 2, login: 'ravi' },
  }));
  await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange')));
  await expect(page.getByRole('heading', { name: 'Access restricted' })).toBeVisible();
  await expect(page.getByRole('dialog')).toHaveCount(0);
  await expect(page.locator('body')).not.toContainText('leela');
});

test('an Admin can inspect invitation and manager history with distinct actor and target', async ({ page }) => {
  await page.route('**/v1/audit', route => route.fulfill({ json: {
    history: [], contacts: [], paused: [], reviews: [],
    access: [{ actor: 'anika', targetAlias: 'leela', role: 'TemplateManager', invitationId: id, state: 'Open',
      at: '2026-12-20T12:00:00Z', reason: 'Template preparation' }],
  } }));
  await page.route('**/v1/deliveries?*', route => route.fulfill({ json: { rows: [], next: null } }));
  await page.goto('/exceptions');
  await page.getByText('Operator audit, consent and template alerts').click();
  await expect(page.getByRole('heading', { name: 'Access history' })).toBeVisible();
  await expect(page.getByText('anika → leela')).toBeVisible();
  await expect(page.getByText('Invitation ' + id)).toBeVisible();
  await expect(page.getByText(/Template preparation/)).toBeVisible();
});
