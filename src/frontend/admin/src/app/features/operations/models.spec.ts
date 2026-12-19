import { describe, expect, it } from 'vitest';
import { parseResponse } from './operations-api';
import { change, commitment, money, type Allocation } from './models';

const period: Allocation = {
  id: 'jan', app: 'retail', start: '2026-01-01', end: '2026-02-01', limit: '100', available: '28.700',
  settled: '69', held: '2.300', version: 3, paused: true, freeze: null, threshold: 0, renewal: '100',
};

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
});
