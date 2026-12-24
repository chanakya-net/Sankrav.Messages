import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { describeGrant } from './grant-display';
import { validateOperatorReason } from './applications';
import { parseResponse } from './operations-api';
import { change, commitment, emptyTotals, money, type Allocation, type Registry, type Usage } from './models';
import {
  budgetSegments, daily, deliveryRate, groupUsageByApp, products, Reports, summarizeOverview, summarizeUsage,
} from './reports.store';

const period: Allocation = {
  id: 'jan', app: 'retail', start: '2026-01-01', end: '2026-02-01', limit: '100', available: '28.700',
  settled: '69', held: '2.300', version: 3, paused: true, freeze: null, threshold: 0, renewal: '100',
};

const sampleUsage = (day: string, application: string, requested: number, delivered: number, read = 0): Usage => ({
  ...emptyTotals(), day, application, tenant: 't1', revision: 'r1', market: 'IN',
  estimate: '0', settled: '0', held: '0', requested, delivered, read,
});

describe('budget display and edits', () => {
  it('preserves decimal precision, disabled periods and deficits', () => {
    expect(commitment(period)).toBe('71.3% committed');
    expect(commitment({ ...period, limit: '0.00000000' })).toBe('Disabled');
    expect(money('-0.00000001')).toBe('₹-0.00000001');
    expect(money('999999999999.99999999')).toBe('₹999999999999.99999999');
    expect(money('0.23000000')).toBe('₹0.230');
  });

  it('keeps statement pending amounts exact and usage counts numeric', () => {
    const text = '{"pending":999999999999.99999999}';
    expect(parseResponse('statements/preview', text)).toEqual({ pending: '999999999999.99999999' });
    expect(parseResponse('statements', '[' + text + ']')).toEqual([{ pending: '999999999999.99999999' }]);
    expect(parseResponse('usage?', '{"pending":2}')).toEqual({ pending: 2 });
    expect(change('Unfreeze', period, { amount: '100' }).amount).toBe('0');
  });

  it('preserves the original period and posting for a correction', () => {
    const input = change('Charge', period, { amount: '0.115', reason: 'Review', entry: '42', evidence: 'statement-1' });
    expect(input).toMatchObject({ expectedVersion: 3, originalEntry: 42, start: period.start, end: period.end,
      renewalScope: 'CurrentPeriodOnly', amount: '0.115', evidence: 'statement-1' });
  });

  it('computes consistent budget segments including fractional rounding and exact totals', () => {
    expect(budgetSegments(period)).toEqual({ settled: 69, held: 2, used: 71 });
    expect(budgetSegments({ ...period, limit: '0' })).toEqual({ settled: 0, held: 0, used: 0 });
    expect(budgetSegments({ ...period, settled: '90', held: '25', available: '0' })).toEqual({ settled: 90, held: 10, used: 100 });
    const fractional = budgetSegments({ ...period, limit: '100', settled: '0.49', held: '0.49', available: '99.02' });
    expect(fractional.used).toBe(1);
    expect(fractional.settled + fractional.held).toBe(1);

    const tiny = summarizeOverview([], [{
      enabled: true, frozen: false, stats: emptyTotals(),
      balance: { ...period, available: '0.00000001', limit: '1.00000002' },
    }], 0);
    expect(tiny.published).toBe(false);
    expect(tiny.hasActivity).toBe(false);
    expect(money(tiny.available)).toBe('₹0.00000001');
    expect(money(tiny.limit)).toBe('₹1.00000002');
  });

  it('detects event-only, mixed event-basis, and multi-attempt submission reports without invalid percentages', () => {
    expect(deliveryRate(0, 0)).toBeNull();
    expect(deliveryRate(0, 5)).toBe(0);
    expect(deliveryRate(2, 1)).toBeNull();
    const mixedEvent = summarizeOverview([sampleUsage('2026-12-20', 'retail', 1, 7, 9)], [], 2, true);
    expect(mixedEvent.published).toBe(true);
    expect(mixedEvent.hasActivity).toBe(true);
    expect(mixedEvent.rate).toBeNull();
    expect(mixedEvent.readRate).toBeNull();
    expect(mixedEvent.delivered).toBe(7);
    expect(mixedEvent.read).toBe(9);

    const multiAttempt = summarizeOverview([{
      ...sampleUsage('2026-12-20', 'retail', 1, 2, 2), accepted: 2, sent: 2, retries: 1,
    }], [], 2, false);
    expect(multiAttempt.multiAttempt).toBe(true);
    expect(multiAttempt.duplicateDeliveries).toBe(true);
    expect(multiAttempt.rate).toBeNull();
    expect(multiAttempt.readRate).toBe(100);
  });
});

describe('multi-application duplicate attention', () => {
  it('preserves per-application duplicate delivery attention across mixed fleet totals', () => {
    const fleetRegistry: Registry = {
      products: [
        { applicationId: 'retail', enabled: true, tenants: ['m1'] },
        { applicationId: 'garage', enabled: true, tenants: ['m1'] },
      ],
      grants: [], configured: [], balances: [], periods: [], freezes: [], asOf: '2026-12-20T12:00:00Z',
    };
    const fleetRows = [
      { ...sampleUsage('2026-12-20', 'retail', 1, 2, 2), accepted: 2, sent: 2, retries: 1 },
      { ...sampleUsage('2026-12-20', 'garage', 10, 0, 0), pending: 10 },
    ];
    const fleetAgg = summarizeUsage(fleetRows);
    const fleetProducts = products(fleetRegistry, '', fleetAgg) ?? [];
    const fleetSub = summarizeOverview(fleetAgg.totals, fleetProducts, 2, false);
    expect(fleetSub.duplicateDeliveries).toBe(true);
    expect(fleetSub.attention.map(p => p.applicationId)).toEqual(['retail']);

    const fleetEvent = summarizeOverview(fleetAgg.totals, fleetProducts, 2, true);
    expect(fleetEvent.duplicateDeliveries).toBe(false);
    expect(fleetEvent.attention).toEqual([]);
  });
});

describe('reporting aggregation and application helpers', () => {
  it('caps daily() date filling at report asOf and groups products in one pass', () => {
    const rows = [sampleUsage('2026-12-01', 'retail', 10, 9), sampleUsage('2026-12-03', 'retail', 4, 4)];
    const filled = daily(rows, { from: '2026-12-01', to: '2026-12-31' }, '2026-12-04T06:00:00Z');
    expect(filled.map(d => [d.day, d.requested])).toEqual([
      ['2026-12-01', 10],
      ['2026-12-02', 0],
      ['2026-12-03', 4],
      ['2026-12-04', 0],
    ]);

    const registry: Registry = {
      products: [{ applicationId: 'retail', enabled: true, tenants: ['m1'] }],
      grants: [], configured: [], balances: [period], periods: [], freezes: [], asOf: '2026-12-03T00:00:00Z',
    };
    const grouped = products(registry, '', groupUsageByApp(rows));
    expect(grouped?.[0]?.stats.requested).toBe(14);
    expect(grouped?.[0]?.balance?.id).toBe('jan');
  });

  it('stabilizes usage rows even when snapshot metadata token is regenerated', () => {
    TestBed.configureTestingModule({ providers: [Reports] });
    const store = TestBed.inject(Reports);
    const rows = [sampleUsage('2026-12-01', 'retail', 10, 9)];
    store.set({
      usage: {
        rows, next: null,
        metadata: { generation: 1, asOf: '2026-12-03T00:00:00Z', stale: false, snapshot: 'token-1',
          filters: { from: '2026-12-01', to: '2026-12-03' } },
      },
    });
    const firstRows = store.data().usage?.rows;
    store.set({
      usage: {
        rows: structuredClone(rows), next: null,
        metadata: { generation: 1, asOf: '2026-12-03T00:01:00Z', stale: false, snapshot: 'token-2',
          filters: { from: '2026-12-01', to: '2026-12-03' } },
      },
    });
    expect(store.data().usage?.rows).toBe(firstRows);
    expect(store.data().usage?.metadata.snapshot).toBe('token-2');
  });

  it('validates C0/C1 control characters and formats scheduled and blocked-at-activation grants', () => {
    expect(validateOperatorReason('   ', false)).toContain('Enter a brief');
    expect(validateOperatorReason('bad\nline', false)).toContain('control');
    expect(validateOperatorReason('bad\u0081char', false)).toContain('control');
    expect(validateOperatorReason('see https://example.test', true)).toContain('URLs');
    expect(validateOperatorReason('see https://example.test', false)).toBe('');
    expect(validateOperatorReason('Approved onboarding', true)).toBe('');

    const scheduledOnly = describeGrant({
      applicationId: 'retail', key: 'receipt', locale: 'en-IN', variant: 'Text',
      current: null, scheduled: '11111111-2222-3333-4444-555555555555',
      effective: '2026-12-25T10:00:00Z', scheduleStatus: 'Scheduled',
    });
    expect(scheduledOnly.label).toContain('Scheduled');
    expect(scheduledOnly.tone).toBe('info');

    const blocked = describeGrant({
      applicationId: 'retail', key: 'receipt', locale: 'en-IN', variant: 'Text',
      current: null, scheduled: null,
      effective: '2026-12-25T10:00:00Z', scheduleStatus: 'Blocked at activation',
    });
    expect(blocked.label).toBe('Blocked at activation');
    expect(blocked.tone).toBe('warn');

    const activeBlocked = describeGrant({
      applicationId: 'retail', key: 'receipt', locale: 'en-IN', variant: 'Text',
      current: 'aaaaaaaa-bbbb-cccc-dddd-000000000001', scheduled: null,
      effective: '2026-12-25T10:00:00Z', scheduleStatus: 'Blocked at activation',
    });
    expect(activeBlocked.label).toContain('Active');
    expect(activeBlocked.detail).toContain('Blocked at activation');
  });
});
