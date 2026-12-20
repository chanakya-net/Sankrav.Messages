import { addTotals, emptyTotals, type Totals, type Usage } from './models';

export interface UsageIndex {
  readonly byApp: ReadonlyMap<string, Totals>;
  readonly duplicateApps: ReadonlySet<string>;
  readonly totals: Totals;
}

export function hasDuplicateDeliveries(totals: Totals): boolean {
  return totals.delivered > totals.requested;
}

export function isItemDuplicate(item: { readonly stats: Totals; readonly duplicateDeliveries?: boolean }): boolean {
  return !!item.duplicateDeliveries || hasDuplicateDeliveries(item.stats);
}

export function hasSourceDuplicates(rowsOrTotals: readonly Usage[] | Totals, totals: Totals): boolean {
  return hasDuplicateDeliveries(totals) || (Array.isArray(rowsOrTotals) && rowsOrTotals.some(hasDuplicateDeliveries));
}

export function hasMultiAttempt(totals: Totals): boolean {
  return totals.retries > 0 || totals.delivered > totals.requested
    || totals.accepted > totals.requested || totals.sent > totals.requested;
}

export function deliveryRate(delivered: number, requested: number): number | null {
  return requested > 0 && delivered >= 0 && delivered <= requested
    ? Math.round((delivered / requested) * 1000) / 10
    : null;
}

export function summarizeUsage(rows: readonly Usage[]): UsageIndex {
  const byApp = new Map<string, Totals>();
  const duplicateApps = new Set<string>();
  const totals = emptyTotals();
  for (const row of rows) {
    addTotals(totals, row);
    if (hasDuplicateDeliveries(row)) duplicateApps.add(row.application);
    let bucket = byApp.get(row.application);
    if (!bucket) {
      bucket = emptyTotals();
      byApp.set(row.application, bucket);
    }
    addTotals(bucket, row);
  }
  return { byApp, duplicateApps, totals };
}
