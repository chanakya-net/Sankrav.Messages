import { expect, test } from './fixtures';

test('approved Meta templates load without a name and keep unsupported formats visible', async ({ page }) => {
  const item = { id: '1', name: 'hello_world', language: 'en_US', category: 'UTILITY',
    components: [{ type: 'BODY', text: 'Hello from Meta' }] };
  await page.route('**/v1/provider-templates?*', route => {
    const query = new URL(route.request().url()).searchParams;
    expect(query.get('approved')).toBe('true');
    expect(query.has('name')).toBe(false);
    if (query.get('after') === 'more+=') {
      return route.fulfill({ json: { items: [item, { ...item, id: '3', name: 'fixed_link',
        components: [{ type: 'BUTTONS', buttons: [{ type: 'URL', text: 'Visit', url: null }] }] }], after: null } });
    }
    return route.fulfill({ json: { items: [item, { ...item, id: '2', name: 'offers',
      components: [{ type: 'CAROUSEL' }] }], after: 'more+=' } });
  });
  await page.goto('/templates');
  await page.locator('#import').click();
  await expect(page.getByText('Hello from Meta')).toBeVisible();
  await expect(page.getByText('Carousels are not supported')).toBeVisible();
  await page.getByText('Load more').click();
  await expect(page.getByText('Fixed links are not supported')).toBeVisible();
  await expect(page.getByText('Load more')).toHaveCount(0);
  await expect(page.locator('article')).toHaveCount(3);
  await expect(page.locator('[data-pick]')).toHaveCount(1);
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
});
