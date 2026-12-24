import { formatUnits, money, units, type MetaRate, type Pricing, type Registry } from './models';

export const priceFields = [
  { key: 'utility', category: 'Utility', label: 'Utility' },
  { key: 'authentication', category: 'Authentication', label: 'OTP' },
  { key: 'marketing', category: 'Marketing', label: 'Marketing' },
] as const;
export type PriceKey = (typeof priceFields)[number]['key'];
export type Prices = Record<PriceKey, string>;

const amount = /^\d{1,9}(\.\d{1,4})?$/;

export function trim(value: string): string {
  return formatUnits(units(value));
}

export function saved(pricing: Pricing): Prices {
  return {
    utility: trim(pricing.utilityPrice), authentication: trim(pricing.authenticationPrice), marketing: trim(pricing.marketingPrice),
  };
}

export function margin(price: string, rate: MetaRate): string {
  return amount.test(price.trim()) ? formatUnits(units(price) - units(rate.price) - units(rate.tax)) : '';
}

/** An unchanged price stays valid even when Meta's rate has risen above it. */
export function priceError(label: string, value: string, minimum: string, original?: string): string {
  const price = value.trim();
  if (!amount.test(price) || units(price) >= units('10000')) return label + ' price: use a number below 10,000 with up to four decimals.';
  if (original !== undefined && units(price) === units(original)) return '';
  return units(price) < units(minimum) ? label + ' price cannot be below ' + money(minimum) + ', Meta\'s rate plus GST.' : '';
}

export function balanceError(value: string): string {
  const balance = value.trim();
  return amount.test(balance) && units(balance) > 0n ? '' : 'Enter a monthly balance above zero with up to four decimals.';
}

export function messages(balance: string, price: string): string {
  if (balanceError(balance) || !amount.test(price.trim()) || !units(price)) return '';
  return (units(balance) / units(price)).toLocaleString('en-IN');
}

/** The renewing balance, from the current period or the most recent one when this month has not started spending yet. */
export function monthlyBalance(registry: Registry, app: string): string | null {
  const period = registry.balances.find(b => b.app === app) ?? registry.periods.find(b => b.app === app);
  return period?.renewal == null ? null : trim(period.renewal);
}
