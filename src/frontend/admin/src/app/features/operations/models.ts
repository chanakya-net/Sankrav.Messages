export interface Pricing { utilityPrice: string; authenticationPrice: string; marketingPrice: string }
export interface MetaRate {
  category: string; price: string; taxPercent: string; tax: string; minimum: string; start: string; actor: string; reason: string;
}
export interface MetaRates { prefix: string; current: MetaRate[]; history: MetaRate[] }
export interface Product {
  applicationId: string; enabled: boolean; tenants: string[];
  displayName?: string; description?: string; credentialVersion?: number; settingsVersion?: number; prefixes?: string[];
  pricing?: Pricing | null;
  perSecond?: number; perDay?: number; perMonth?: number; thisMonth?: number; lastAttempt?: string;
  credential?: { version: number; created: string; revoked: boolean; ready?: string; issue?: string; brokerUser: string };
}
export interface Grant {
  applicationId: string; key: string; current: string | null; locale: string; variant: string;
  scheduled?: string | null; effective?: string | null; scheduleStatus?: string | null;
}
export interface Allocation {
  app: string; id: string; start: string; end: string; version: number; paused: boolean; freeze: string | null;
  limit: string; available: string; held: string; settled: string; threshold: number; renewal: string | null;
}
export interface Registry {
  products: Product[]; grants: Grant[]; configured: string[]; balances: Allocation[];
  periods: Allocation[]; freezes: string[]; asOf: string;
}
export interface Budget {
  priced?: boolean; enforced?: boolean;
  period: Allocation | null; nextReset: string | null; pricingUnavailable: number;
  rates: {category: string; prefix: string; price: string; version: string; cost?: string | null;
    remaining: number | null; insufficient: boolean}[];
  oldestReservations: {dispatchId: string; attempt: number; amount: string; created: string; period?: string}[];
}
export interface Entry {
  id: number; actor: string; kind: string; reason: string; recorded: string; alerts: number[];
  before: string; after: string; evidence: string; originalEntry: number; operation: string;
}
export interface Ledger { entries: Entry[]; next: string | null }
export interface Statement {
  id: number; application: string; month: string; revision: number; variance: string;
  payable: string; ledger: string; pending: string; actor: string; frozen: boolean; source: string; releasedBy: string | null;
}
export interface AccessChange {
  actor: string;
  targetId?: string;
  targetAlias?: string;
  invitationId?: string;
  role?: string;
  at: string;
  previous?: string;
  state: string;
  reason?: string;
  operationId?: string;
}

export interface Audit {
  access?: AccessChange[];
  history: {actor: string; at: string; action: string; reason: string; applicationId: string}[];
  contacts: {app: string; tenant: string; kind: string; purpose: string; recorded: string; until: string}[];
  paused: {key: string; number: number; status: string; stop: string}[];
  reviews: {actor: string; at: string; dispatchId: string; action: string; reason: string}[];
}
export const counts = ['requested', 'accepted', 'sent', 'delivered', 'read', 'failed', 'blocked',
  'suppressed', 'unknown', 'pending', 'retries', 'unpriced'] as const;
export type Totals = Record<typeof counts[number], number>;
export interface Usage extends Totals {
  day: string; application: string; tenant: string; revision: string; market: string;
  estimate: string; settled: string; held: string;
}
export interface Row extends Usage {
  dispatch: string; processing: string; status: string; reason: string; submitted: string; correlation: string; conflict: boolean;
}
export interface Report<T> {
  rows: T[]; next: string | null;
  metadata: {generation: number; asOf: string; stale: boolean; snapshot: string; filters: {from: string; to: string}};
}
export interface Detail {
  destination: string; recovery: string | null;
  attempts: {number: number; startedAt: string; result: string; errorCode: string; reference: string;
    price: {market: string; version: string; currency: string; tier: string; ceiling: string; category: string; source: string};
    coverage: {amount: string; cost: string | null; costTax: string | null; outcome: string; period: string}[];
    postings: {id: number; settledDelta: string}[]}[];
  evidence: {attempt: number; kind: string; providerTime: string; received: string; billable: boolean | null; code: number}[];
}

export function emptyTotals(): Totals {
  return {
    requested: 0, accepted: 0, sent: 0, delivered: 0, read: 0, failed: 0,
    blocked: 0, suppressed: 0, unknown: 0, pending: 0, retries: 0, unpriced: 0,
  };
}

export function addTotals(target: Totals, source: Totals): void {
  for (const key of counts) target[key] += source[key];
}

export function hasAnyCount(totals: Totals): boolean {
  for (const key of counts) {
    if (totals[key] > 0) return true;
  }
  return false;
}

export function aggregate(rows: readonly Usage[]): Totals {
  const result = emptyTotals();
  for (const row of rows) addTotals(result, row);
  return result;
}

export function units(value: string): bigint {
  const trimmed = value.trim();
  if (!trimmed) return 0n;
  const negative = trimmed.startsWith('-');
  const [whole, fraction = ''] = trimmed.replace(/^[+-]/, '').split('.');
  const scaled = BigInt((whole || '0') + fraction.slice(0, 8).padEnd(8, '0'));
  return negative ? -scaled : scaled;
}

export function formatUnits(total: bigint): string {
  const sign = total < 0n ? '-' : '';
  const abs = total < 0n ? -total : total;
  const padded = abs.toString().padStart(9, '0');
  const whole = padded.slice(0, -8);
  const fraction = padded.slice(-8).replace(/0+$/, '');
  return sign + (fraction ? `${whole}.${fraction}` : whole);
}

export function sumMoney(values: readonly string[]): string {
  let total = 0n;
  for (const value of values) total += units(value);
  return formatUnits(total);
}

export function commitment(period: Allocation): string {
  const limit = units(period.limit);
  if (!limit) return 'Disabled';
  const tenths = ((limit - units(period.available)) * 1000n + limit / 2n) / limit;
  return String(tenths / 10n) + '.' + String(tenths % 10n) + '% committed';
}

export function money(value?: string | null): string {
  if (value == null) return '—';
  const [whole, fraction = ''] = value.split('.');
  return '₹' + whole + '.' + fraction.replace(/0+$/, '').padEnd(3, '0');
}

export function month() {
  const now = new Date(Date.now() + 330 * 60000);
  const boundary = (offset: number) => new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth() + offset, 1, -5, -30)).toISOString();
  return { start: boundary(0), end: boundary(1) };
}

export function funding(b: Allocation): string {
  if (b.freeze || b.paused) return b.freeze || 'Paused';
  if (b.limit === '0' || /^0\.0+$/.test(b.limit)) return 'Disabled';
  return b.threshold === 100 ? 'Exhausted' : b.threshold ? 'Low funds' : 'Funded';
}
export function grants(registry: Registry, app: string) {
  return registry.grants.filter(g => g.applicationId === app);
}
export function periods(registry: Registry, app: string) {
  return registry.periods.filter(p => p.app === app);
}
export function current(registry: Registry, app: string) {
  return registry.products.find(p => p.applicationId === app);
}

export function change(kind: string, b: Allocation | null | undefined, f: Record<string, FormDataEntryValue>) {
  return {
    kind, expectedVersion: b?.version ?? 0, start: b?.start ?? month().start, end: b?.end ?? month().end,
    amount: kind === 'Unfreeze' ? '0' : f['amount'], reason: f['reason'], monthly: !!f['monthly'], paused: !!f['paused'],
    renewalScope: f['future'] ? 'CurrentAndFuture' : 'CurrentPeriodOnly',
    evidence: f['evidence'] || null, originalEntry: f['entry'] ? Number(f['entry']) : null,
    dispatchId: f['dispatch'] || null, attempt: f['attempt'] ? Number(f['attempt']) : null,
  };
}

export function releaseCandidates(statements: Statement[]): Set<number> {
  const latest = new Map<string, Statement>();
  const frozen = new Set<string>();
  for (const item of statements) {
    const key = item.application + ':' + item.month;
    if (item.frozen) frozen.add(key);
    if ((latest.get(key)?.revision ?? 0) < item.revision) latest.set(key, item);
  }
  const ids = new Set<number>();
  for (const [key, statement] of latest) {
    if (frozen.has(key)) ids.add(statement.id);
  }
  return ids;
}
