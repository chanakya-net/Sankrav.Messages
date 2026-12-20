import { patchState, signalStore, withMethods, withState } from '@ngrx/signals';
import { parseInr } from '../../shared/chart-palette';
import { aggregate, type Allocation, type Audit, type Registry, type Report, type Row, type Usage } from './models';
import { RequestCancelled } from '../../core/api';
import type { OperationsApi } from './operations-api';

interface Data {
  registry?: Registry; usage?: Report<Usage>; messages?: Report<Row>; audit?: Audit;
}

export const Reports = signalStore(withState<{data: Data}>({ data: {} }),
  withMethods(store => ({ set(data: Data) { patchState(store, { data }); } })));


export function daily(rows: Usage[]) {
  return Array.from(new Set(rows.map(r => r.day))).map(day => ({ day, ...aggregate(rows.filter(r => r.day === day)) }));
}

export function products(registry: Registry | undefined, app: string, rows: Usage[]) {
  return registry?.products.filter(p => !app || app === p.applicationId).map(p => ({
    ...p, balance: registry.balances.find(b => b.app === p.applicationId),
    stats: aggregate(rows.filter(r => r.application === p.applicationId)),
    frozen: registry.freezes.includes('') || registry.freezes.includes(p.applicationId),
  }));
}

export function usedPercent(balance: Allocation): number {
  const limit = parseInr(balance.limit);
  if (limit <= 0) return 0;
  const used = Math.max(0, limit - parseInr(balance.available));
  return Math.min(100, Math.round((used / limit) * 100));
}

export function deliveryRate(delivered: number, requested: number): number {
  return requested > 0 ? Math.round((delivered / requested) * 1000) / 10 : 0;
}

const ADVANCED_KEYS = ['tenant', 'events', 'order', 'revision', 'market', 'status', 'correlation'];

export function advancedFilterCount(filters: Record<string, string>): number {
  return ADVANCED_KEYS.filter(key => !!filters[key]).length;
}

export function summarizeOverview(rows: Usage[], list: readonly { balance?: Allocation }[]) {
  const totals = aggregate(rows);
  let available = 0;
  let limit = 0;
  let fundedCount = 0;
  for (const item of list) {
    if (!item.balance) continue;
    fundedCount++;
    available += parseInr(item.balance.available);
    limit += parseInr(item.balance.limit);
  }
  return {
    requested: totals.requested,
    delivered: totals.delivered,
    read: totals.read,
    issues: totals.failed + totals.blocked,
    rate: deliveryRate(totals.delivered, totals.requested),
    readRate: deliveryRate(totals.read, totals.delivered),
    available: available.toFixed(3),
    limit: limit.toFixed(3),
    fundedCount,
  };
}

export async function fetchReports(api: OperationsApi, screen: string, filters: Record<string,string>, cursor: string,
  background: boolean, selection: { firstPage: boolean; active: () => boolean }): Promise<Data> {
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
