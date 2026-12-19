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
import { budgetConfig, outcomeConfig, type OverviewProductSummary } from './overview-charts.config';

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
  readonly outcomeMode = signal<'products' | 'funnel'>('products');
  readonly outcomesCanvas = viewChild<ElementRef<HTMLCanvasElement>>('outcomesCanvas');
  readonly budgetsCanvas = viewChild<ElementRef<HTMLCanvasElement>>('budgetsCanvas');

  readonly hasProducts = computed(() => this.products().length > 0);
  readonly hasBudgets = computed(() => this.products().some(p => !!p.balance));
  private readonly palette = computed(() => resolveChartPalette(this.doc, this.theme.palette(), this.theme.isDark()));

  private outcomesChart: Chart<'bar'> | null = null;
  private budgetsChart: Chart<'bar'> | null = null;

  constructor() {
    effect(() => {
      const canvas = this.outcomesCanvas()?.nativeElement;
      const rows = this.products();
      const palette = this.palette();
      const mode = this.outcomeMode();
      this.outcomesChart = this.sync(this.outcomesChart, canvas, rows.length ? outcomeConfig(rows, mode, palette) : null);
    });

    effect(() => {
      const canvas = this.budgetsCanvas()?.nativeElement;
      const rows = this.products();
      const palette = this.palette();
      const active = rows.some(row => !!row.balance);
      this.budgetsChart = this.sync(this.budgetsChart, canvas, active ? budgetConfig(rows, palette) : null);
    });

    this.destroyRef.onDestroy(() => {
      this.outcomesChart?.destroy();
      this.budgetsChart?.destroy();
    });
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
