import { patchState, signalStore, withMethods, withState } from '@ngrx/signals';
import {
  addTotals,
  aggregate,
  counts,
  emptyTotals,
  hasAnyCount,
  sumMoney,
  units,
  type Allocation,
  type Audit,
  type Registry,
  type Report,
  type Row,
  type Totals,
  type Usage,
} from './models';
import { RequestCancelled } from '../../core/api';
import {
  deliveryRate, hasDuplicateDeliveries, hasMultiAttempt, hasSourceDuplicates, isItemDuplicate, summarizeUsage, type UsageIndex,
} from './metrics';
import type { OperationsApi } from './operations-api';

export { deliveryRate, hasDuplicateDeliveries, hasMultiAttempt, summarizeUsage };

interface Data {
  registry?: Registry; usage?: Report<Usage>; messages?: Report<Row>; audit?: Audit;
}

function sameUsageRow(a: Usage, b: Usage): boolean {
  if (a.day !== b.day || a.application !== b.application || a.tenant !== b.tenant
    || a.revision !== b.revision || a.market !== b.market) return false;
  if (a.estimate !== b.estimate || a.settled !== b.settled || a.held !== b.held) return false;
  for (const key of counts) {
    if (a[key] !== b[key]) return false;
  }
  return true;
}

function stabilizeUsage(prior: Report<Usage> | undefined, next: Report<Usage> | undefined): Report<Usage> | undefined {
  if (!prior || !next || prior === next) return next;
  if (prior.rows.length !== next.rows.length) return next;
  for (let i = 0; i < prior.rows.length; i++) {
    if (!sameUsageRow(prior.rows[i], next.rows[i])) return next;
  }
  return { ...next, rows: prior.rows };
}

export const Reports = signalStore(
  withState<{ data: Data }>({ data: {} }),
  withMethods(store => ({
    set(next: Data) {
      const prior = store.data();
      patchState(store, {
        data: {
          registry: next.registry,
          usage: stabilizeUsage(prior.usage, next.usage),
          messages: next.messages,
          audit: next.audit,
        },
      });
    },
  })),
);

export function istDate(iso?: string): string {
  if (!iso) return '';
  const ms = Date.parse(iso);
  if (!Number.isFinite(ms)) return '';
  return new Date(ms + 330 * 60000).toISOString().slice(0, 10);
}

function dateRange(from?: string, to?: string, cap?: string): string[] {
  if (!from || !to) return [];
  const effectiveTo = cap && cap < to ? cap : to;
  const start = Date.parse(`${from}T00:00:00Z`);
  const end = Date.parse(`${effectiveTo}T00:00:00Z`);
  if (!Number.isFinite(start) || !Number.isFinite(end) || end < start) return [];
  const days = Math.min(93, Math.floor((end - start) / 86400000) + 1);
  const out: string[] = [];
  for (let i = 0; i < days; i++) out.push(new Date(start + i * 86400000).toISOString().slice(0, 10));
  return out;
}

export function daily(rows: readonly Usage[], range?: { readonly from?: string; readonly to?: string }, asOf?: string) {
  const byDay = new Map<string, Totals>();
  let latestRowDay = '';
  for (const row of rows) {
    if (row.day > latestRowDay) latestRowDay = row.day;
    let bucket = byDay.get(row.day);
    if (!bucket) {
      bucket = emptyTotals();
      byDay.set(row.day, bucket);
    }
    addTotals(bucket, row);
  }
  if (!byDay.size) return [];
  const horizon = asOf && asOf.length === 10 ? asOf : istDate(asOf);
  const cap = horizon && latestRowDay > horizon ? latestRowDay : horizon;
  const span = dateRange(range?.from, range?.to, cap);
  const keys = span.length ? span : Array.from(byDay.keys()).sort();
  const result = [];
  for (const day of keys) result.push({ day, ...(byDay.get(day) ?? emptyTotals()) });
  return result;
}

export function groupUsageByApp(rows: readonly Usage[]): ReadonlyMap<string, Totals> {
  const byApp = new Map<string, Totals>();
  for (const row of rows) {
    let bucket = byApp.get(row.application);
    if (!bucket) {
      bucket = emptyTotals();
      byApp.set(row.application, bucket);
    }
    addTotals(bucket, row);
  }
  return byApp;
}

export function products(
  registry: Registry | undefined,
  app: string,
  rowsOrIndex: readonly Usage[] | ReadonlyMap<string, Totals> | UsageIndex,
) {
  if (!registry) return undefined;
  let statsByApp: ReadonlyMap<string, Totals>;
  let duplicateApps: ReadonlySet<string>;
  if (rowsOrIndex instanceof Map) {
    statsByApp = rowsOrIndex;
    duplicateApps = new Set();
  } else if (Array.isArray(rowsOrIndex)) {
    const indexed = summarizeUsage(rowsOrIndex);
    statsByApp = indexed.byApp;
    duplicateApps = indexed.duplicateApps;
  } else {
    const indexed = rowsOrIndex as UsageIndex;
    statsByApp = indexed.byApp;
    duplicateApps = indexed.duplicateApps;
  }
  const balanceByApp = new Map<string, Allocation>();
  for (const balance of registry.balances) balanceByApp.set(balance.app, balance);
  const freezes = new Set(registry.freezes);
  const globalFreeze = freezes.has('');
  const result = [];
  for (const p of registry.products) {
    if (app && app !== p.applicationId) continue;
    const stats = statsByApp.get(p.applicationId) ?? emptyTotals();
    result.push({
      ...p,
      balance: balanceByApp.get(p.applicationId),
      stats,
      duplicateDeliveries: duplicateApps.has(p.applicationId) || hasDuplicateDeliveries(stats),
      frozen: globalFreeze || freezes.has(p.applicationId),
    });
  }
  return result;
}

function clampUnits(value: bigint, limit: bigint): bigint {
  return value < 0n ? 0n : value > limit ? limit : value;
}

function roundUnitsPct(part: bigint, limit: bigint): number {
  return Math.min(100, Math.max(0, Number((part * 100n + limit / 2n) / limit)));
}

export function budgetSegments(balance: Allocation): { readonly settled: number; readonly held: number; readonly used: number } {
  const limit = units(balance.limit);
  if (limit <= 0n) return { settled: 0, held: 0, used: 0 };
  const usedUnits = clampUnits(limit - units(balance.available), limit);
  const settledUnits = clampUnits(units(balance.settled), limit);
  const heldUnits = clampUnits(units(balance.held), limit);
  const used = roundUnitsPct(usedUnits, limit);
  let settled = Math.min(used, roundUnitsPct(settledUnits, limit));
  let held = Math.min(used - settled, roundUnitsPct(heldUnits, limit));
  if (settled + held < used && settledUnits + heldUnits > 0n) {
    const residual = used - settled - held;
    const settledRem = (settledUnits * 100n) - BigInt(settled) * limit;
    const heldRem = (heldUnits * 100n) - BigInt(held) * limit;
    if (heldUnits > 0n && heldRem > settledRem) held += residual;
    else if (settledUnits > 0n) settled += residual;
    else held += residual;
  }
  return { settled, held, used };
}

const ADVANCED_KEYS = ['tenant', 'events', 'order', 'revision', 'market', 'status', 'correlation'];

export function advancedFilterCount(filters: Record<string, string>): number {
  let count = 0;
  for (const key of ADVANCED_KEYS) {
    if (filters[key]) count++;
  }
  return count;
}

function needsAttention(item: {
  readonly enabled: boolean;
  readonly frozen: boolean;
  readonly stats: Totals;
  readonly duplicateDeliveries?: boolean;
  readonly balance?: Allocation;
}, eventBasis: boolean): boolean {
  if (item.stats.failed + item.stats.blocked > 0 || item.frozen || !item.enabled) return true;
  if (!eventBasis && isItemDuplicate(item)) return true;
  const bal = item.balance;
  return !!bal && (!!bal.freeze || !!bal.paused || bal.threshold >= 80);
}

export function summarizeOverview<T extends {
  readonly enabled: boolean;
  readonly frozen: boolean;
  readonly stats: Totals;
  readonly duplicateDeliveries?: boolean;
  readonly balance?: Allocation;
}>(rowsOrTotals: readonly Usage[] | Totals, list: readonly T[], generation = 1, eventBasis = false) {
  const totals = Array.isArray(rowsOrTotals) ? aggregate(rowsOrTotals) : (rowsOrTotals as Totals);
  const availables: string[] = [];
  const limits: string[] = [];
  const attention: T[] = [];
  let duplicate = hasSourceDuplicates(rowsOrTotals, totals);
  for (const item of list) {
    if (item.balance) {
      availables.push(item.balance.available);
      limits.push(item.balance.limit);
    }
    if (isItemDuplicate(item)) duplicate = true;
    if (needsAttention(item, eventBasis)) attention.push(item);
  }
  const duplicateDeliveries = !eventBasis && duplicate;
  const multiAttempt = !eventBasis && (hasMultiAttempt(totals) || duplicate);
  return {
    published: generation > 0,
    hasActivity: hasAnyCount(totals),
    hasRequested: totals.requested > 0,
    hasDelivered: totals.delivered > 0,
    eventBasis,
    multiAttempt,
    duplicateDeliveries,
    retries: totals.retries,
    requested: totals.requested,
    delivered: totals.delivered,
    read: totals.read,
    issues: totals.failed + totals.blocked,
    rate: eventBasis || multiAttempt ? null : deliveryRate(totals.delivered, totals.requested),
    readRate: eventBasis ? null : deliveryRate(totals.read, totals.delivered),
    available: sumMoney(availables),
    limit: sumMoney(limits),
    fundedCount: availables.length,
    attention,
  };
}

export async function fetchReports(
  api: OperationsApi,
  screen: string,
  filters: Record<string, string>,
  cursor: string,
  background: boolean,
  selection: { firstPage: boolean; active: () => boolean },
): Promise<Data> {
  const request = <T>(path: string) => {
    if (!selection.active()) throw new RequestCancelled();
    return api.request<T>(path, 'GET', undefined, '', background);
  };
  const registry = await request<Registry>('applications');
  const data: Data = { registry };
  if (screen === 'exceptions' && !background) data.audit = await request<Audit>('audit');
  if (screen === 'overview' || screen === 'usage') {
    const params = new URLSearchParams(filters);
    if (screen === 'usage') {
      if (cursor) params.set(selection.firstPage ? 'snapshot' : 'cursor', cursor);
      data.messages = await request<Report<Row>>('messages?' + params);
      const meta = data.messages.metadata;
      params.delete('cursor');
      params.set('from', meta.filters.from);
      params.set('to', meta.filters.to);
      params.set('snapshot', meta.snapshot);
    }
    data.usage = await request<Report<Usage>>('usage?' + params);
  }
  return data;
}

export function retainSensitiveReport(screen: string, background: boolean, next: Data, prior: Data) {
  const auditStale = screen === 'exceptions' && background;
  return { data: auditStale ? { ...next, audit: prior.audit } : next, auditStale };
}

export function reloadPage(): void {
  location.reload();
}
