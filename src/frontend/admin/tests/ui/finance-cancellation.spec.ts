import { expect, test } from './fixtures';

test('leaving finance while proof preparation is pending cancels the protected read', async ({ page }) => {
  let release!: () => void;
  let settled!: () => void;
  const gate = new Promise<void>(resolve => release = resolve);
  const completion = new Promise<void>(resolve => settled = resolve);
  let financialReads = 0;
  await page.route('**/v1/session/proofs', async route => {
    const target = route.request().postDataJSON().target as string;
    if (target.endsWith('/budget')) {
      await gate;
      try {
        await route.fulfill({ json: { grant: 'late-proof', expires: 'later' } });
      } catch {
        // The client cancelled the route after its view was destroyed.
      } finally {
        settled();
      }
    } else await route.fulfill({ json: { grant: 'fixture-proof', expires: 'later' } });
  });
  await page.route('**/v1/applications/*/budget', route => {
    financialReads++;
    return route.fulfill({ json: { period: null, nextReset: null, pricingUnavailable: 0, rates: [], oldestReservations: [] } });
  });
  await page.route('**/v1/statements', route => {
    financialReads++;
    return route.fulfill({ json: [] });
  });
  const started = page.waitForRequest(req => req.url().endsWith('/v1/session/proofs')
    && (req.postDataJSON().target as string).endsWith('/budget'));
  await page.goto('/budgets');
  await started;
  await page.getByRole('button', {name:'Templates', exact:true}).click();
  await expect(page.getByRole('heading', {name:'Templates'})).toBeVisible();
  release();
  await completion;
  expect(financialReads).toBe(0);
  await expect(page.getByRole('alert')).toHaveCount(0);
});
