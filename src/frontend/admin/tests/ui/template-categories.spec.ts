import { expect, test } from './fixtures';

test('authentication uses a fixed preview and submits only copy-code options for validation', async ({ page }) => {
  await page.route('**/v1/template-preview', route => route.fulfill({ json: { issues: [] } }));
  await page.goto('/templates');
  await page.locator('#new').click();
  await expect(page.locator('#category')).toHaveValue('UTILITY');
  await page.locator('#category').selectOption('AUTHENTICATION');
  await page.locator('#key').fill('login_code');
  await page.locator('#name').fill('Login');
  await page.locator('#purpose').fill('Verify sign-in');
  const next = page.getByRole('button', { name: 'Next', exact: true });
  await next.click();
  await expect(page.locator('#body, #header, #footer, #add, #variant')).toHaveCount(0);
  await expect(page.locator('.bubble')).toContainText('123456');
  await expect(page.locator('.bubble')).toContainText('do not share');
  await page.locator('#security').uncheck();
  await page.locator('#expiration').fill('1');
  await expect(page.locator('.bubble')).not.toContainText('do not share');
  await expect(page.locator('.bubble')).toContainText('expires in 1 minute.');
  await expect(page.locator('.bubble__action')).toHaveText('Copy code');
  await page.locator('#copyButtonText').fill('Copy pickup code');
  await page.locator('#exampleReference').fill('J1042');
  await expect(page.locator('.bubble__action')).toHaveText('Copy pickup code');
  await expect(page.locator('.bubble')).toContainText('J1042-123456');
  await page.locator('#exampleReference').clear();
  await expect(page.locator('.bubble')).not.toContainText('J1042');
  await page.locator('#exampleReference').fill('J1051');
  await next.click();
  await next.click();
  const request = page.waitForRequest('**/v1/template-preview');
  await page.locator('#validate').click();
  expect((await request).postDataJSON()).toMatchObject({
    category: 'AUTHENTICATION', authentication: { expirationMinutes: 1, securityRecommendation: false, copyButtonText: 'Copy pickup code' },
    body: '{{1}}', named: false, buttons: [], bodyFields: [{ name: '1', example: 'J1051-123456', limit: 15 }],
  });
  await expect(page.locator('#issues')).toContainText('Local checks passed');
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
});

test('Android autofill requires an app and explicit zero-tap acknowledgement', async ({ page }) => {
  await page.goto('/templates');
  await page.locator('#new').click();
  await page.locator('#category').selectOption('AUTHENTICATION');
  const next = page.getByRole('button', { name: 'Next', exact: true });
  await next.click();
  await page.locator('#otpType').selectOption('ONE_TAP');
  await page.locator('#autofillText').fill('Verify pickup');
  await expect(page.locator('.bubble__action')).toHaveText('Verify pickup');
  await page.locator('#packageName0').fill('com.example.garage');
  await page.locator('#signatureHash0').fill('K8a/AINcGX7');
  await page.locator('#otpType').selectOption('ZERO_TAP');
  await expect(page.locator('#zeroTapTerms')).not.toBeChecked();
  await next.click();
  await expect(page.locator('#zeroTapTerms')).toBeVisible();
  await page.locator('#zeroTapTerms').check();
  await page.locator('#otpType').selectOption('COPY_CODE');
  await expect(page.locator('#packageName0, #zeroTapTerms')).toHaveCount(0);
  await expect(page.locator('.bubble__action')).toHaveText('Copy code');
});

test('marketing retains edits across category switches and keeps opt-out advice nonblocking', async ({ page }) => {
  await page.route('**/v1/template-preview', route => route.fulfill({ json: { issues: [], advice: 'Consider opt-out.' } }));
  await page.goto('/templates');
  await page.locator('#new').click();
  await page.locator('#category').selectOption('MARKETING');
  const next = page.getByRole('button', { name: 'Next', exact: true });
  await next.click();
  await page.locator('#body').fill('Get 20% off all bags through Sunday!');
  await page.getByRole('button', { name: 'Previous', exact: true }).click();
  await page.locator('#category').selectOption('AUTHENTICATION');
  await page.locator('#category').selectOption('MARKETING');
  await next.click();
  await expect(page.locator('#body')).toHaveValue('Get 20% off all bags through Sunday!');
  await next.click();
  await next.click();
  await page.locator('#validate').click();
  await expect(page.locator('#issues')).toContainText('Consider opt-out.');
  await expect(page.locator('#save')).toBeEnabled();
});
