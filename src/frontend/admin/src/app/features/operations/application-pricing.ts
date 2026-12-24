import { ChangeDetectionStrategy, Component, computed, DestroyRef, inject, input, type OnInit, signal } from '@angular/core';
import { SessionStore } from '../../core/session.store';
import { money, units, type MetaRate, type MetaRates, type Product } from './models';
import { OperationsApi } from './operations-api';
import { balanceError, margin, messages, priceError, priceFields, saved, trim, type PriceKey, type Prices } from './pricing';

export interface PricingEdit { utility: number; authentication: number; marketing: number; monthlyBalance: number | null }

@Component({
  selector: 'mb-application-pricing',
  templateUrl: './application-pricing.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ApplicationPricing implements OnInit {
  readonly product = input<Product>();
  readonly balance = input<string | null>(null);
  readonly rates = signal<MetaRate[]>([]);
  readonly failed = signal(false);
  readonly enabled = signal(true);
  readonly prices = signal<Prices>({ utility: '', authentication: '', marketing: '' });
  readonly monthly = signal('');
  readonly money = money;
  readonly original = computed(() => {
    const pricing = this.product()?.pricing;
    return pricing ? saved(pricing) : null;
  });
  readonly fields = computed(() => priceFields.flatMap(field => {
    const rate = this.rates().find(item => item.category === field.category);
    if (!rate) return [];
    const value = this.prices()[field.key];
    const earned = margin(value, rate);
    return [{
      ...field, rate, value,
      error: priceError(field.label, value, rate.minimum, this.original()?.[field.key]),
      cost: money(rate.minimum), margin: earned, atCost: earned !== '' && trim(value) === trim(rate.minimum),
    }];
  }));
  readonly capacity = computed(() => this.fields()[0]?.error ? '' : messages(this.monthly(), this.prices().utility));
  private readonly api = inject(OperationsApi);
  private readonly session = inject(SessionStore);
  private readonly destroy = inject(DestroyRef);

  ngOnInit(): void {
    this.enabled.set(!this.product() || !!this.original());
    this.monthly.set(this.balance() ?? '');
    void this.load();
  }

  async load(): Promise<void> {
    const epoch = this.session.epoch();
    this.failed.set(false);
    try {
      const result = await this.api.request<MetaRates>('meta-rates');
      if (!this.session.active(epoch, !this.destroy.destroyed)) return;
      const minimum = (category: string) => trim(result.current.find(rate => rate.category === category)?.minimum ?? '0');
      this.prices.set(this.original() ?? {
        utility: minimum('Utility'), authentication: minimum('Authentication'), marketing: minimum('Marketing'),
      });
      this.rates.set(result.current);
    } catch {
      if (this.session.active(epoch, !this.destroy.destroyed)) this.failed.set(true);
    }
  }

  setPrice(key: PriceKey, value: string): void {
    this.prices.set({ ...this.prices(), [key]: value });
  }

  error(): string {
    if (!this.enabled()) return '';
    if (!this.fields().length) return this.original() ? '' : 'Wait for Meta\'s rates to load, then set the prices.';
    return this.fields().find(field => field.error)?.error ?? (this.balanceKept() ? '' : balanceError(this.monthly()));
  }

  /** A saved application keeps its balance, even an empty or zero one, until someone edits the field. */
  private balanceKept(): boolean {
    return !!this.original() && this.monthly().trim() === (this.balance() ?? '');
  }

  /** Undefined when nothing changed, so an unrelated edit leaves prices and balance untouched. */
  value(): PricingEdit | undefined {
    if (!this.enabled() || !this.fields().length) return undefined;
    const prices = this.prices();
    const before = this.original();
    const same = !!before && priceFields.every(({ key }) => units(prices[key]) === units(before[key]));
    const sameBalance = this.balanceKept();
    return same && sameBalance ? undefined : {
      utility: Number(prices.utility), authentication: Number(prices.authentication), marketing: Number(prices.marketing),
      monthlyBalance: sameBalance ? null : Number(this.monthly()),
    };
  }
}
