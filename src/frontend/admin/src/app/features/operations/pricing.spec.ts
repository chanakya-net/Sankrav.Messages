import { describe, expect, it } from 'vitest';
import { blockReason } from '../../shared/block-reason';
import { rateError, startDay } from './meta-rates';
import type { Allocation, MetaRate, Registry } from './models';
import { parseResponse } from './operations-api';
import { balanceError, margin, messages, monthlyBalance, priceError, saved, trim } from './pricing';

const rate: MetaRate = {
  category: 'Utility', price: '0.115', taxPercent: '18', tax: '0.0207', minimum: '0.1357', start: '2026-09-30T18:30:00Z',
  actor: 'system', reason: 'Rate card',
};
const period = (app: string, limit: string, renewal: string | null) => ({ app, limit, renewal } as Allocation);
const registry = (balances: Allocation[], periods: Allocation[]) => ({ balances, periods } as unknown as Registry);

describe('application prices', () => {
  it('accepts the exact minimum and refuses anything lower or more precise', () => {
    expect(priceError('Utility', '0.1357', '0.1357')).toBe('');
    expect(priceError('Utility', ' 0.2 ', '0.1357')).toBe('');
    expect(priceError('Utility', '0.1356', '0.1357')).toContain('cannot be below ₹0.1357');
    for (const bad of ['', '-1', '0.13571', '1e3', '10000', 'abc']) {
      expect(priceError('Utility', bad, '0.1357')).toContain('up to four decimals');
    }
  });

  it('keeps an unchanged price after Meta raises its rate but checks a changed one', () => {
    expect(priceError('Utility', '0.1500', '0.2000', '0.15')).toBe('');
    expect(priceError('Utility', '0.16', '0.2000', '0.15')).toContain('cannot be below');
  });

  it('computes margin and capacity without floating point rounding', () => {
    expect(margin('0.2', rate)).toBe('0.0643');
    expect(margin('0.1357', rate)).toBe('0');
    expect(margin('x', rate)).toBe('');
    expect(messages('1000', '0.2')).toBe('5,000');
    expect(messages('1000', '0')).toBe('');
    expect(messages('', '0.2')).toBe('');
  });

  it('requires a positive monthly balance', () => {
    expect(balanceError('0.5')).toBe('');
    for (const bad of ['', '0', '-5', '1.23456']) expect(balanceError(bad)).not.toBe('');
  });

  it('prefers the renewing balance and falls back to an earlier period', () => {
    expect(monthlyBalance(registry([period('retail', '80', '100.0000')], []), 'retail')).toBe('100');
    expect(monthlyBalance(registry([], [period('retail', '80', '90')]), 'retail')).toBe('90');
    expect(monthlyBalance(registry([], [period('retail', '80', null)]), 'retail')).toBeNull();
    expect(monthlyBalance(registry([], []), 'retail')).toBeNull();
  });

  it('keeps wire decimals exact', () => {
    const text = '{"pricing":{"utilityPrice":0.1357,"authenticationPrice":0.20000000,"marketingPrice":1.0185}}';
    const data = parseResponse('applications', text) as { pricing: Parameters<typeof saved>[0] };
    expect(saved(data.pricing)).toEqual({ utility: '0.1357', authentication: '0.2', marketing: '1.0185' });
    expect(trim('18.00')).toBe('18');
  });
});

describe('blocked messages', () => {
  it('explains balance and price blocks and keeps other codes', () => {
    expect(blockReason('BudgetExceeded')).toContain('not enough balance');
    expect(blockReason('PolicyBlocked')).toBe('PolicyBlocked');
    expect(blockReason(null)).toBe('');
  });
});

describe('Meta rates', () => {
  it('validates each field before asking for confirmation', () => {
    const input = { price: '0.115', tax: '18', start: '2027-01-01', reason: 'Rate card' };
    const check = (change: Partial<typeof input>) => rateError({ ...input, ...change }, '2026-10-01');
    expect(check({})).toBe('');
    expect(check({ start: '2026-10-01' })).toBe('');
    expect(check({ price: '0' })).toContain('above zero');
    expect(check({ tax: '101' })).toContain('GST');
    expect(check({ start: '' })).toContain('Choose the date');
    for (const start of ['2026-09-30', '2101-01-01']) expect(check({ start })).toContain('from 1 Oct 2026');
    expect(check({ reason: 'https://example.com' })).toContain('without links');
  });

  it('shows the start date in Asia/Kolkata time', () => {
    expect(startDay('2026-09-30T18:30:00Z')).toBe('1 Oct 2026');
  });
});
