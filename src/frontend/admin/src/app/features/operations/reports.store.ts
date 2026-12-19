import { patchState, signalStore, withMethods, withState } from '@ngrx/signals';
import { aggregate, type Audit, type Registry, type Report, type Row, type Usage } from './models';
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

export async function fetchReports(api: OperationsApi, screen: string, filters: Record<string,string>, cursor: string,
  background: boolean, firstPage = false): Promise<Data> {
  const request = <T>(path: string) => api.request<T>(path, 'GET', undefined, '', background);
  const registry = await request<Registry>('applications');
  const data: Data = { registry };
  if (screen === 'exceptions') data.audit = await request<Audit>('audit');
  if (screen === 'overview' || screen === 'usage') {
    const params = new URLSearchParams(filters);
    if (screen === 'usage') {
      if (cursor) params.set(firstPage ? 'snapshot' : 'cursor', cursor);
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
