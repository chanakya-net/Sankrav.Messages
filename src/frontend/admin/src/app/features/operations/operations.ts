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
import { DatePipe } from '@angular/common';
import { LucideChartColumn, LucideArrowRight, LucideDownload, LucideRefreshCw, LucideSlidersHorizontal } from '@lucide/angular';
import { SessionStore } from '../../core/session.store';
import { blockReason } from '../../shared/block-reason';
import { time } from '../../shared/time';
import { Applications } from './applications';
import { DailyActivityChart } from './charts/daily-activity-chart';
import { OverviewCharts } from './charts/overview-charts';
import { Finance } from './finance';
import { commitment, counts, money, type Detail, type Row } from './models';
import { deliveryRate, hasMultiAttempt, summarizeUsage } from './metrics';
import { OperationsApi } from './operations-api';
import {
  advancedFilterCount,
  budgetSegments,
  daily,
  fetchReports,
  istDate,
  products,
  reloadPage,
  retainSensitiveReport,
  Reports,
  summarizeOverview,
} from './reports.store';

@Component({
  selector: 'mb-operations',
  providers: [OperationsApi, Reports],
  imports: [DatePipe, LucideChartColumn, LucideArrowRight, Applications, Finance,
     OverviewCharts, DailyActivityChart, LucideRefreshCw, LucideDownload, LucideSlidersHorizontal],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './operations.html',
})
export class Operations {
  readonly screen = input.required<string>();
  readonly paused = input(false);
  readonly review = output<void>();
  readonly open = output<string>();
  readonly session = inject(SessionStore);
  readonly api = inject(OperationsApi);
  readonly store = inject(Reports);
  readonly data = this.store.data;
  readonly counts = counts;
  readonly money = money;
  readonly blockReason = blockReason;
  readonly time = time;
  readonly commitment = commitment;
  readonly budgetSegments = budgetSegments;
  readonly deliveryRate = deliveryRate;
  readonly hasMultiAttempt = hasMultiAttempt;
  readonly reloadPage = reloadPage;
  readonly failed = signal(false);
  readonly loading = signal(false);
  readonly manualLoading = signal(false);
  readonly auditStale = signal(false);
  readonly detailStale = signal(false);
  readonly financeRefresh = signal(0);
  readonly moreFilters = signal(false);
  readonly expandedProduct = signal('');
  readonly detail = signal<Detail | null>(null);
  readonly selected = signal('');
  readonly filters = signal<Record<string, string>>({});
  readonly cursors = signal(['']);
  readonly page = signal(0);
  readonly usage = computed(() => this.data().usage?.rows ?? []);
  readonly usageHorizon = computed(() => {
    const meta = this.data().usage?.metadata;
    return meta ? `${meta.filters.from}|${meta.filters.to}|${istDate(meta.asOf)}` : '';
  });
  readonly usageAgg = computed(() => summarizeUsage(this.usage()));
  readonly days = computed(() => {
    const [from = '', to = '', cap = ''] = this.usageHorizon().split('|');
    return daily(this.usage(), from && to ? { from, to } : undefined, cap || undefined);
  });
  readonly products = computed(() => products(this.data().registry, this.filters()['application'], this.usageAgg()));
  readonly summary = computed(() =>
    summarizeOverview(
      this.usageAgg().totals,
      this.products() ?? [],
      this.data().usage?.metadata.generation ?? 0,
      this.filters()['events'] === 'true',
    ),
  );
  readonly advancedCount = computed(() => advancedFilterCount(this.filters()));

  private serial = 0;
  private selection = '';

  constructor() {
    effect(() => {
      this.screen();
      void untracked(this.load.bind(this));
    });
    const timer = setInterval(() => {
      if (this.paused() || document.hidden || this.loading() || this.session.pending() || this.session.unavailable()) return;
      if (this.detail()) this.detailStale.set(true);
      else if (this.page() === 0) void this.load(true);
    }, 40000);
    inject(DestroyRef).onDestroy(() => {
      this.serial++;
      clearInterval(timer);
    });
  }

  async load(background = false, requested?: number, refreshFinance = false): Promise<void> {
    const page = requested ?? 0;
    const serial = ++this.serial;
    const epoch = this.session.epoch();
    const screen = this.screen();
    this.loading.set(true);
    this.manualLoading.set(!background);
    if (!background) {
      this.session.clear();
      this.detail.set(null);
      this.detailStale.set(false);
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
      const data = await fetchReports(this.api, screen, filters, token, background, {
        firstPage: page === 0, active: () => this.session.active(epoch, serial === this.serial),
      });
      if (!this.session.active(epoch, serial === this.serial)) return;
      if (data.messages) {
        if (!page) this.cursors.set([data.messages.metadata.snapshot]);
        if (data.messages.next) this.cursors.set([...this.cursors().slice(0, page + 1), data.messages.next]);
      }
      this.failed.set(false);
      this.page.set(page);
      const snapshot = retainSensitiveReport(screen, background, data, this.data());
      this.auditStale.set(snapshot.auditStale);
      this.store.set(snapshot.data);
      this.financeRefresh.set(this.financeRefresh() + Number(refreshFinance));
    } catch (error) {
      if (this.session.active(epoch, serial === this.serial)) {
        this.failed.set(true);
        await this.session.report(error);
      }
    } finally {
      if (serial === this.serial) {
        this.loading.set(false);
        this.manualLoading.set(false);
      }
    }
  }

  apply(form: HTMLFormElement): void {
    const values: Record<string, string> = {};
    for (const [key, value] of new FormData(form).entries()) {
      if (value) values[key] = String(value);
    }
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
    const epoch = this.session.epoch();
    void this.session.run(async () => {
      const detail = await this.api.request<Detail>('messages/' + row.dispatch + this.path());
      if (!this.session.active(epoch, serial === this.serial)) return;
      this.selected.set(row.dispatch + row.day);
      this.detail.set(detail);
      this.detailStale.set(false);
    });
  }

  export(): void {
    void this.session.run(this.api.export.bind(this.api, this.path()));
  }
}
