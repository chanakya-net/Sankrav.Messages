import {
  ChangeDetectionStrategy,
  Component,
  computed,
  DestroyRef,
  effect,
  inject,
  input,
  output,
  signal,
  untracked,
} from '@angular/core';
import { LucideDownload, LucideRefreshCw, LucideSlidersHorizontal } from '@lucide/angular';
import { SessionStore } from '../../core/session.store';
import { time } from '../../shared/time';
import { DailyActivityChart } from './charts/daily-activity-chart';
import { OverviewCharts } from './charts/overview-charts';
import { Finance } from './finance';
import { commitment, counts, money, type Detail, type Row } from './models';
import { OperationsApi } from './operations-api';
import {
  advancedFilterCount,
  daily,
  deliveryRate,
  fetchReports,
  products,
  Reports,
  summarizeOverview,
  usedPercent,
} from './reports.store';

@Component({
  selector: 'mb-operations',
  providers: [OperationsApi, Reports],
  imports: [Finance, OverviewCharts, DailyActivityChart, LucideRefreshCw, LucideDownload, LucideSlidersHorizontal],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './operations.html',
})
export class Operations {
  readonly screen = input.required<string>();
  readonly open = output<string>();
  readonly session = inject(SessionStore);
  readonly api = inject(OperationsApi);
  readonly store = inject(Reports);
  readonly data = this.store.data;
  readonly counts = counts;
  readonly money = money;
  readonly time = time;
  readonly commitment = commitment;
  readonly usedPercent = usedPercent;
  readonly deliveryRate = deliveryRate;
  readonly failed = signal(false);
  readonly loading = signal(false);
  readonly moreFilters = signal(false);
  readonly expandedProduct = signal('');
  readonly detail = signal<Detail | null>(null);
  readonly selected = signal('');
  readonly filters = signal<Record<string, string>>({});
  readonly cursors = signal(['']);
  readonly page = signal(0);
  readonly usage = computed(() => this.data().usage?.rows ?? []);
  readonly days = computed(() => daily(this.usage()));
  readonly products = computed(() => products(this.data().registry, this.filters()['application'], this.usage()));
  readonly summary = computed(() => summarizeOverview(this.usage(), this.products() ?? []));
  readonly advancedCount = computed(() => advancedFilterCount(this.filters()));

  private serial = 0;
  private selection = '';

  constructor() {
    effect(() => {
      this.screen();
      untracked(() => void this.load());
    });
    const timer = setInterval(() => {
      if (!document.hidden && !this.loading() && !this.session.pending() && this.page() === 0 && !this.detail()) {
        void this.load(true);
      }
    }, 40000);
    inject(DestroyRef).onDestroy(() => {
      this.serial++;
      this.api.stop.next();
      clearInterval(timer);
    });
  }

  async load(background = false, requested?: number): Promise<void> {
    const page = requested ?? 0;
    const serial = ++this.serial;
    const screen = this.screen();
    this.loading.set(true);
    if (!background) {
      this.session.clear();
      this.detail.set(null);
    }
    const selection = JSON.stringify([screen, this.filters()]);
    if (this.selection !== selection) {
      this.selection = selection;
      this.store.set({ registry: this.data().registry });
      this.cursors.set(['']);
      this.page.set(0);
      this.failed.set(false);
    }
    try {
      const filters = requested == null ? this.filters() : this.snapshotFilters();
      const token = requested == null ? '' : this.cursors()[page];
      const data = await fetchReports(this.api, screen, filters, token, background, page === 0);
      if (serial !== this.serial) return;
      if (!page && data.messages) this.cursors.set([data.messages.metadata.snapshot]);
      this.failed.set(false);
      this.page.set(page);
      this.store.set(data);
      if (data.messages?.next) this.cursors.set([...this.cursors().slice(0, page + 1), data.messages.next]);
    } catch (error) {
      if (serial === this.serial) {
        this.failed.set(true);
        await this.session.report(error);
      }
    } finally {
      if (serial === this.serial) this.loading.set(false);
    }
  }

  apply(form: HTMLFormElement): void {
    const values: Record<string, string> = {};
    new FormData(form).forEach((value, key) => {
      if (value) values[key] = String(value);
    });
    this.filters.set(values);
    void this.load();
  }

  drill(app: string, screen: string): void {
    this.filters.set({ ...this.snapshotFilters(), application: app });
    this.open.emit(screen);
  }

  private snapshotFilters() {
    const dates = this.data().usage?.metadata.filters;
    return dates ? { ...this.filters(), from: dates.from, to: dates.to } : this.filters();
  }

  path(): string {
    return '?' + new URLSearchParams({ ...this.snapshotFilters(), snapshot: this.data().usage?.metadata.snapshot ?? '' });
  }

  inspect(row: Row): void {
    const serial = this.serial;
    void this.session.run(async () => {
      const detail = await this.api.request<Detail>('messages/' + row.dispatch + this.path());
      if (serial !== this.serial) return;
      this.selected.set(row.dispatch + row.day);
      this.detail.set(detail);
    });
  }

  export(): void {
    void this.session.run(this.api.export.bind(this.api, this.path()));
  }
}
