import { DOCUMENT } from '@angular/common';
import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  computed,
  effect,
  inject,
  input,
  viewChild,
  type ElementRef,
} from '@angular/core';
import {
  ArcElement,
  Chart,
  DoughnutController,
  Legend,
  Tooltip,
  type ChartConfiguration,
} from 'chart.js';
import { SankravThemeService } from '../../../core/sankrav-theme.service';
import { formatInrTick, parseInr, resolveChartPalette, type ChartPalette } from '../../../shared/chart-palette';
import { money, type Allocation } from '../models';

Chart.register(DoughnutController, ArcElement, Legend, Tooltip);

function doughnutConfig(
  values: readonly [number, number, number],
  palette: ChartPalette,
): ChartConfiguration<'doughnut'> {
  return {
    type: 'doughnut',
    data: {
      labels: ['Settled', 'Held', 'Available'],
      datasets: [{
        data: [...values],
        backgroundColor: [palette.primaryFill, palette.warnFill, palette.successFill],
        borderColor: palette.tooltipBg,
        borderWidth: 2,
      }],
    },
    options: {
      responsive: true,
      maintainAspectRatio: false,
      animation: false,
      cutout: '66%',
      plugins: {
        legend: {
          position: 'bottom',
          labels: { usePointStyle: true, boxWidth: 8, color: palette.legendColor },
        },
        tooltip: {
          backgroundColor: palette.tooltipBg,
          titleColor: palette.tooltipText,
          bodyColor: palette.tooltipText,
          borderColor: palette.tooltipBorder,
          borderWidth: 1,
          padding: 10,
          callbacks: {
            label: ctx => `${ctx.label}: ${formatInrTick(Number(ctx.parsed))}`,
          },
        },
      },
    },
  };
}

@Component({
  selector: 'mb-budget-chart',
  templateUrl: './budget-chart.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class BudgetChart {
  private readonly theme = inject(SankravThemeService);
  private readonly doc = inject(DOCUMENT);
  private readonly destroyRef = inject(DestroyRef);

  readonly allocation = input<Allocation | null | undefined>(null);
  readonly canvasRef = viewChild<ElementRef<HTMLCanvasElement>>('budgetCanvas');
  readonly money = money;
  private readonly paletteKey = computed(() => `${this.theme.palette()}:${this.theme.isDark()}`);
  private readonly palette = computed(() => resolveChartPalette(this.doc, this.theme.palette(), this.theme.isDark()));

  readonly hasLimit = computed(() => parseInr(this.allocation()?.limit) > 0);
  readonly chartSummary = computed(() => {
    const b = this.allocation();
    if (!b) return 'No allocated funds in this period.';
    return `INR budget breakdown: Settled ${money(b.settled)}, Held ${money(b.held)}, Available ${money(b.available)}.`;
  });

  private chart: Chart<'doughnut'> | null = null;
  private lastKey = '';

  constructor() {
    effect(() => this.sync(this.canvasRef()?.nativeElement, this.allocation()));
    this.destroyRef.onDestroy(() => {
      this.chart?.destroy();
      this.chart = null;
    });
  }

  private sync(canvas: HTMLCanvasElement | undefined, period: Allocation | null | undefined): void {
    const settled = parseInr(period?.settled);
    const held = parseInr(period?.held);
    const available = Math.max(0, parseInr(period?.available));
    const valid = !!canvas && !!period && settled + held + available > 0;
    const key = valid ? `${this.paletteKey()}|${period.settled}:${period.held}:${period.available}` : '';
    if (key === this.lastKey && this.chart) return;
    this.lastKey = key;
    if (!valid) {
      this.chart?.destroy();
      this.chart = null;
      return;
    }
    const config = doughnutConfig([settled, held, available], this.palette());
    if (this.chart) {
      this.chart.data = config.data;
      this.chart.options = config.options ?? {};
      this.chart.update('none');
      return;
    }
    try {
      const ctx = canvas.getContext('2d');
      this.chart = ctx ? new Chart(ctx, config) : null;
    } catch {
      this.chart = null;
    }
  }
}
