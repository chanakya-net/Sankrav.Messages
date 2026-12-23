import { expect, revision, session, test } from './fixtures';

const fields = [{ name: '1', type: 'Text', limit: 15, example: '123456' },
  { name: '2', type: 'Text', limit: 60, example: 'Login' }];
const preset = {
  ...revision.draft, named: false, locale: 'en-US', key: '', purpose: '', category: 'AUTHENTICATION', name: 'Verify OTP usecase',
  body: 'OTP Code: {{1}}. This is your OTP code for {{2}}. For your security, do not share this code.',
  bodyFields: fields,
  authentication: { libraryTemplateName: 'verify_otp_usecase', securityRecommendation: true, expirationMinutes: null },
};
const example = {
  category: 'UTILITY', name: 'service_reminder', header: '', footer: '', buttons: [], topic: 'SERVICE', useCase: 'REMINDER',
  industries: ['AUTO'], body: 'Your service is today.',
  draft: { ...revision.draft, locale: 'en-US', key: '', body: 'Your service is today.' },
};
const items = [example, {
  ...example, category: preset.category, name: 'verify_otp_usecase', topic: 'VERIFICATION', industries: ['FINANCIAL_SERVICES'],
  body: 'OTP Code: 123456. This is your OTP code for Login.', draft: preset,
}];

test.beforeEach(async ({ page }) => {
  await page.route('**/v1/session', route => route.fulfill({ json: { ...session, locales: ['en-US', 'en-GB'] } }));
  await page.route('**/v1/template-library?locale=*', route => route.fulfill({ json: items }));
  await page.route('**/v1/template-preview', route => route.fulfill({ json: { issues: [] } }));
  await page.goto('/templates');
});

test('Meta library filters, previews and starts an editable utility copy', async ({ page }) => {
  await page.locator('#library').click();
  await expect(page.locator('.bubble')).toContainText('Your service is today.');
  await page.getByLabel('Search library').fill('missing');
  await expect(page.getByText(/No matches/)).toBeVisible();
  await page.getByLabel('Search library').fill('auto');
  await page.getByLabel('Topic').selectOption('SERVICE');
  await page.locator('#use-library').click();
  await expect(page.locator('#key')).toBeEditable();
  await page.getByRole('button', { name: 'Next', exact: true }).click();
  await expect(page.locator('#body')).toHaveValue(example.body);
  await page.locator('#body').fill('Your appointment is tomorrow.');
  await expect(page.locator('.bubble')).toContainText('tomorrow');
});

for (const fixed of [true, false]) {
  test('OTP purpose ' + (fixed ? 'from library as a constant' : 'from new as a per-job field'), async ({ page }) => {
    if (fixed) {
      await page.locator('#library').click();
      await page.getByRole('button', { name: /Authentication \(OTP\)/ }).click();
      await expect(page.locator('.bubble')).toContainText('code for Login.');
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
      await page.locator('#use-library').click();
    } else {
      await page.locator('#new').click();
      await page.locator('#category').selectOption('AUTHENTICATION');
      await page.locator('#otpFormat').selectOption('verify_otp_usecase');
    }
    await page.locator('#key').fill('job_code');
    await page.locator('#name').fill('Pickup');
    await page.locator('#purpose').fill('Verify collection of vehicle');
    const next = page.getByRole('button', { name: 'Next', exact: true });
    await next.click();
    await page.locator('#purposeMode').selectOption(fixed ? 'fixed' : 'dynamic');
    const purpose = fixed ? 'Vehicle pickup' : 'Vehicle pickup for JC-1042';
    await page.locator('#otpPurpose').fill(purpose);
    await expect(page.locator('.bubble')).toContainText('code for ' + purpose + '.');
    await expect(page.locator('.bubble__action')).toHaveText('Copy code');
    await expect(page.locator('#body, #copyButtonText')).toHaveCount(0);
    await page.locator('#expiration').fill('3');
    await page.locator('#deliverySeconds').fill('90');
    await expect(page.locator('.bubble')).toContainText('expires in 3 minutes.');
    await next.click();
    await next.click();
    const request = page.waitForRequest('**/v1/template-preview');
    await page.locator('#validate').click();
    const draft = (await request).postDataJSON();
    expect(draft.authentication).toMatchObject({ expirationMinutes: 3, deliverySeconds: 90 });
    expect(draft.authentication.fixedPurpose ?? null).toEqual(fixed ? purpose : null);
    expect(draft.bodyFields).toEqual(fixed ? [fields[0]] : [fields[0], { ...fields[1], example: purpose }]);
    await expect(page.locator('#issues')).toContainText('Local checks passed');
  });
}
