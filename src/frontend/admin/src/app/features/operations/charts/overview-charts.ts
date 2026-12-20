import { DOCUMENT } from '@angular/common';
import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  computed,
  effect,
  inject,
  input,
  signal,
  viewChild,
  type ElementRef,
} from '@angular/core';
import {
  BarController,
  BarElement,
  CategoryScale,
  Chart,
  Legend,
  LinearScale,
  Tooltip,
  type ChartConfiguration,
} from 'chart.js';
import { SankravThemeService } from '../../../core/sankrav-theme.service';
import { resolveChartPalette } from '../../../shared/chart-palette';
import { hasAnyCount, money } from '../models';
import {
  budgetConfig,
  budgetsSignature,
  computePipelineStages,
  outcomeConfig,
  outcomesSignature,
  type OverviewProductSummary,
} from './overview-charts.config';

Chart.register(BarController, BarElement, CategoryScale, LinearScale, Legend, Tooltip);

@Component({
  selector: 'mb-overview-charts',
  templateUrl: './overview-charts.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class OverviewCharts {
  private readonly theme = inject(SankravThemeService);
  private readonly doc = inject(DOCUMENT);
  private readonly destroyRef = inject(DestroyRef);

  readonly products = input.required<readonly OverviewProductSummary[]>();
  readonly eventBasis = input(false);
  readonly outcomeMode = signal<'products' | 'funnel'>('products');
  readonly outcomesTableOpen = signal(false);
  readonly budgetsTableOpen = signal(false);
  readonly outcomesCanvas = viewChild<ElementRef<HTMLCanvasElement>>('outcomesCanvas');
  readonly budgetsCanvas = viewChild<ElementRef<HTMLCanvasElement>>('budgetsCanvas');
  readonly money = money;

  readonly effectiveMode = computed<'products' | 'funnel'>(() => (this.eventBasis() ? 'products' : this.outcomeMode()));
  readonly hasActivity = computed(() => this.products().some(p => hasAnyCount(p.stats)));
  readonly fundedProducts = computed(() => this.products().filter(p => !!p.balance));
  readonly hasBudgets = computed(() => this.fundedProducts().length > 0);
  readonly pipelineStages = computed(() => computePipelineStages(this.products()));
  private readonly paletteKey = computed(() => `${this.theme.palette()}:${this.theme.isDark()}`);
  private readonly palette = computed(() => resolveChartPalette(this.doc, this.theme.palette(), this.theme.isDark()));

  readonly outcomesSummary = computed(() => {
    const rows = this.products();
    if (this.effectiveMode() === 'funnel') {
      const stages = this.pipelineStages().map(s => `${s.label} ${s.count}`).join(', ');
      return `Delivery pipeline stages: ${stages}.`;
    }
    let requested = 0;
    let delivered = 0;
    let failed = 0;
    for (const r of rows) {
      requested += r.stats.requested;
      delivered += r.stats.delivered;
      failed += r.stats.failed + r.stats.blocked;
    }
    return `Delivery outcomes by product across ${rows.length} applications: `
      + `${delivered} delivered, ${requested} requested, ${failed} failed or blocked.`;
  });

  readonly budgetsSummary = computed(() =>
    `INR budget allocation across ${this.fundedProducts().length} funded applications.`,
  );

  private outcomesChart: Chart<'bar'> | null = null;
  private budgetsChart: Chart<'bar'> | null = null;
  private lastOutcomesKey = '';
  private lastBudgetsKey = '';

  constructor() {
    effect(() => {
      const canvas = this.outcomesCanvas()?.nativeElement;
      const rows = this.products();
      const active = this.hasActivity();
      const mode = this.effectiveMode();
      const key = active ? `${this.paletteKey()}|${outcomesSignature(rows, mode)}` : '';
      if (key === this.lastOutcomesKey && this.outcomesChart) return;
      this.lastOutcomesKey = key;
      this.outcomesChart = this.sync(this.outcomesChart, canvas, active ? outcomeConfig(rows, mode, this.palette()) : null);
    });

    effect(() => {
      const canvas = this.budgetsCanvas()?.nativeElement;
      const funded = this.fundedProducts();
      const key = funded.length ? `${this.paletteKey()}|${budgetsSignature(funded)}` : '';
      if (key === this.lastBudgetsKey && this.budgetsChart) return;
      this.lastBudgetsKey = key;
      this.budgetsChart = this.sync(this.budgetsChart, canvas, funded.length ? budgetConfig(funded, this.palette()) : null);
    });

    this.destroyRef.onDestroy(() => {
      this.outcomesChart?.destroy();
      this.budgetsChart?.destroy();
    });
  }

  onOutcomesToggle(event: Event): void {
    this.outcomesTableOpen.set(event.target instanceof HTMLDetailsElement && event.target.open);
  }

  onBudgetsToggle(event: Event): void {
    this.budgetsTableOpen.set(event.target instanceof HTMLDetailsElement && event.target.open);
  }

  private sync(
    existing: Chart<'bar'> | null,
    canvas: HTMLCanvasElement | undefined,
    config: ChartConfiguration<'bar'> | null,
  ): Chart<'bar'> | null {
    if (!canvas || !config) {
      existing?.destroy();
      return null;
    }
    if (existing) {
      existing.data = config.data;
      existing.options = config.options ?? {};
      existing.update('none');
      return existing;
    }
    try {
      const ctx = canvas.getContext('2d');
      return ctx ? new Chart(ctx, config) : null;
    } catch {
      return null;
    }
  }
}
