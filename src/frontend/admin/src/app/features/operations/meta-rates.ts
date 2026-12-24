import { ChangeDetectionStrategy, Component, computed, DestroyRef, inject, type OnInit, signal } from '@angular/core';
import { SessionStore } from '../../core/session.store';
import { Dialog } from '../../shared/dialog';
import { money, units, type MetaRate, type MetaRates } from './models';
import { OperationsApi } from './operations-api';
import { priceFields, trim } from './pricing';

const zone = 'Asia/Kolkata';
const lastDay = '2100-12-31';

function isoDay(value: string | Date): string {
  return new Date(value).toLocaleDateString('en-CA', { timeZone: zone });
}

export function startDay(value: string): string {
  return new Date(value).toLocaleDateString('en-IN', { timeZone: zone, dateStyle: 'medium' });
}

export function rateError({ price, tax, start, reason }: Record<string, string>, earliest: string): string {
  if (!/^\d{1,4}(\.\d{1,8})?$/.test(price) || !units(price)) return 'Enter Meta\'s rate as a number above zero.';
  if (!/^\d{1,3}(\.\d{1,2})?$/.test(tax) || Number(tax) > 100) return 'Enter a GST percentage from 0 to 100.';
  if (!/^\d{4}-\d{2}-\d{2}$/.test(start)) return 'Choose the date this rate starts.';
  if (start < earliest || start > lastDay) return 'Choose a start date from ' + startDay(earliest) + ' to ' + startDay(lastDay) + '.';
  return !reason || reason.length > 160 || reason.includes('://') ? 'Enter a short audit reason without links.' : '';
}

@Component({
  selector: 'mb-meta-rates',
  templateUrl: './meta-rates.html',
  providers: [OperationsApi],
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class MetaRatesPage implements OnInit {
  readonly data = signal<MetaRates | null>(null);
  readonly failed = signal(false);
  readonly error = signal('');
  readonly session = inject(SessionStore);
  readonly fields = priceFields;
  readonly money = money;
  readonly trim = trim;
  readonly startDay = startDay;
  readonly today = isoDay(new Date());
  readonly lastDay = lastDay;
  readonly category = signal<string>(priceFields[0].category);
  readonly earliest = computed(() => {
    const rate = this.data()?.current.find(item => item.category === this.category());
    return rate ? isoDay(rate.start) : '';
  });
  private readonly api = inject(OperationsApi);
  private readonly dialog = inject(Dialog);
  private readonly destroy = inject(DestroyRef);

  ngOnInit(): void {
    void this.load();
  }

  label(category: string): string {
    return priceFields.find(field => field.category === category)?.label ?? category;
  }

  upcoming(rate: MetaRate): boolean {
    return new Date(rate.start).getTime() > Date.now();
  }

  reload(): void {
    this.session.clear();
    void this.load();
  }

  async load(): Promise<void> {
    const epoch = this.session.epoch();
    this.failed.set(false);
    try {
      const data = await this.api.request<MetaRates>('meta-rates');
      if (this.session.active(epoch, !this.destroy.destroyed)) this.data.set(data);
    } catch (error) {
      if (!this.session.active(epoch, !this.destroy.destroyed)) return;
      this.failed.set(true);
      await this.session.report(error);
    }
  }

  save(form: HTMLFormElement): void {
    const input = Object.fromEntries([...new FormData(form)].map(([key, value]) => [key, String(value).trim()]));
    const { category, price, tax, start, reason } = input;
    this.error.set(rateError(input, this.earliest()));
    if (this.error()) return;
    const epoch = this.session.epoch();
    void this.session.run(async () => {
      const summary = [this.label(category), money(price) + ' plus ' + tax + '% GST', 'from ' + startDay(start + 'T00:00:00+05:30'),
        'Existing application prices stay as they are.'].join(' · ');
      if (!await this.dialog.ask('Record this Meta rate?', summary, ['Cancel', 'Record rate'], this.destroy)) return;
      if (!this.session.active(epoch, !this.destroy.destroyed)) return;
      await this.api.request('meta-rates', 'POST', { category, price: Number(price), taxPercent: Number(tax), start, reason });
      if (!this.session.active(epoch, !this.destroy.destroyed)) return;
      form.reset();
      this.category.set(priceFields[0].category);
      this.session.setNotice('Meta rate recorded.');
      await this.load();
    });
  }
}
