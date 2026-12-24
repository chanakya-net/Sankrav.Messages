import { join } from 'node:path';
import { test as base, expect, type Page, type Route, type TestInfo } from '@playwright/test';

const root = join(process.cwd(), '../../backend/src/MessageBridge.Admin/wwwroot');
const policy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
export const id = 'aaaaaaaa-bbbb-cccc-dddd-000000000001';
export const path = '/v1/template-revisions/' + id;
export const session = {
  role: 'Admin', accessVersion: 1,
  capabilities: ['Session', 'Templates', 'Author', 'Review', 'Summaries', 'People', 'Administration', 'Finance',
    'Publication', 'Delivery', 'Test', 'Reports', 'Provider'],
  login: 'operator', sessionId: 'fixture-session', expires: 'later', scope: 'simulation:local',
  locales: ['en-IN', 'hi-IN'], simulation: true,
  csrf: 'fixture-token', accountPortal: 'https://accounts.test', freshMinutes: 60, maxBytes: 1024,
};
const apps = ['garage', 'retail'];
const draft = {
  category: 'UTILITY', name: 'Receipt', key: 'receipt', purpose: 'Payments', locale: 'en-IN', variant: 'Text', named: true,
  header: '', body: 'Thank you', footer: '', headerFields: [], bodyFields: [], buttons: [], proposed: [],
};
export const revision = {
  id, draft, key: draft.key, locale: draft.locale, variant: draft.variant, status: 'Approved', version: 5,
  category: 'UTILITY', observed: new Date().toISOString(), number: 2, providerName: 'receipt',
};
export const catalog = {
  rows: [{ ...revision, name: draft.name, state: revision.status, active: { retail: 1 } }], apps, more: false,
};
const impact = {
  asOf: revision.observed, usage: [],
  rows: apps.map(applicationId => ({ applicationId, waiting: 0, grant: null, current: null, previous: null })),
};
const reportMetadata = {
  generation: 1, asOf: revision.observed, stale: false, snapshot: 'fixture-snapshot',
  filters: { from: '2026-12-01', to: '2026-12-31' },
};
const metaRate = (category: string, price: number, tax: number, minimum: number) => ({
  category, price, taxPercent: 18, tax, minimum, start: '2026-09-30T18:30:00Z', actor: 'system', reason: 'Meta rate card for India',
});
export const metaRates = {
  prefix: '+91', history: [],
  current: [
    metaRate('Utility', 0.115, 0.0207, 0.1357), metaRate('Authentication', 0.115, 0.0207, 0.1357),
    metaRate('Marketing', 0.8631, 0.155358, 1.0185),
  ],
};
const responses: Record<string, unknown> = {
  '/v1/meta-rates': metaRates,
  '/v1/session': session,
  '/auth/logout-start': { csrf: 'local-logout-token' },
  '/auth/start': { csrf: 'anonymous', environment: 'simulation', accountPortal: 'https://accounts.test' },
  '/v1/templates': catalog,
  '/v1/applications': {
    products: apps.map(applicationId => ({ applicationId, enabled: true, tenants: ['market'] })),
    configured: apps, grants: [], balances: [], periods: [], freezes: [], asOf: revision.observed,
  },
  '/v1/audit': { history: [], contacts: [], paused: [], reviews: [] },
  '/v1/messages': { rows: [], next: null, metadata: reportMetadata },
  '/v1/usage': { rows: [], metadata: reportMetadata },
  [path]: { revision, issues: [], operation: null },
  [path + '/impact']: impact,
  [path + '/history']: [{ action: 'Created', actor: 'operator', at: revision.observed, version: 1 }],
  '/v1/templates/receipt/revisions': [revision],
};

async function handle(route: Route, failures: string[]): Promise<void> {
  const url = new URL(route.request().url());
  const key = url.pathname;
  if (url.origin === 'https://admin.test') {
    const pages = ['/', '/templates', '/test-send', '/sign-in', '/join', '/people',
      '/overview', '/applications', '/usage', '/budgets', '/meta-rates', '/exceptions'];
    if (pages.includes(key)) {
      return route.fulfill({ path: join(root, 'index.html'), headers: { 'Content-Security-Policy': policy } });
    }
    const asset = /^\/((main|styles|chunk)-[\w-]+\.(js|css)|sankrav-theme-startup\.v1\.js|manifest\.webmanifest)$/;
    const media = /^\/(favicon[\w-]*\.(svg|ico|png)|(fonts|brand|icons)\/[\w.-]+)$/;
    if (asset.test(key) || media.test(key)) {
      return route.fulfill({ path: join(root, key) });
    }
    if (key === '/v1/session/proofs' && route.request().method() === 'POST') {
      const proof = route.request().postDataJSON();
      expect(proof.target).toMatch(/^\/v1\//);
      expect(proof.requestId).toMatch(/^[0-9a-f-]{36}$/);
      return route.fulfill({ json: { grant: 'fixture-proof', expires: new Date(Date.now() + 120000).toISOString() } });
    }
    if (key === '/v1/session/activity') return route.fulfill({ status: 204 });
    if (route.request().method() === 'GET' && Object.hasOwn(responses, key)) return route.fulfill({ json: responses[key] });
  }
  failures.push('Unexpected request ' + url.href);
  await route.abort();
}

export const test = base.extend({
  page: async ({ page }, use) => {
    const failures: string[] = [];
    page.on('pageerror', error => failures.push(error.message));
    page.on('console', message => {
      if (message.type() === 'error' && !message.text().startsWith('Failed to load resource:')) failures.push(message.text());
    });
    await page.route('**/*', route => handle(route, failures));
    await use(page);
    expect(failures).toEqual([]);
  },
});

export { expect };

export async function navigate(page: Page, name: string): Promise<void> {
  await page.locator('.mb-topbar').waitFor();
  const toggle = page.getByRole('button', { name: 'Open navigation' });
  if (await toggle.isVisible()) await toggle.click();
  await page.getByRole('navigation').getByRole('button', { name, exact: true }).click();
}

// Opt-in, fixture-only screenshots. Never capture credentials or real Identity pages.
export async function captureAccess(page: Page, info: TestInfo, name: string): Promise<void> {
  if (process.env['MB_ACCESS_EVIDENCE'] !== '1') return;
  await page.evaluate(async () => {
    await document.fonts.ready;
  });
  await page.screenshot({ path: '.ui-audit/operator-access/' + name + '-' + info.project.name + '.png', fullPage: true });
}
