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
  Filler,
  Legend,
  LinearScale,
  LineController,
  LineElement,
  PointElement,
  Tooltip,
  type ChartConfiguration,
} from 'chart.js';
import { SankravThemeService } from '../../../core/sankrav-theme.service';
import { formatShortDate, resolveChartPalette, withAlpha, type ChartPalette } from '../../../shared/chart-palette';
import type { Totals } from '../models';

Chart.register(
  BarController,
  BarElement,
  LineController,
  LineElement,
  PointElement,
  Filler,
  CategoryScale,
  LinearScale,
  Legend,
  Tooltip,
);

export interface DailyPoint extends Totals {
  readonly day: string;
}

function volumeChartConfig(days: readonly DailyPoint[], palette: ChartPalette): ChartConfiguration<'bar'> {
  return {
    type: 'bar',
    data: {
      labels: days.map(d => formatShortDate(d.day)),
      datasets: [
        { label: 'Requested', data: days.map(d => d.requested), backgroundColor: palette.primaryFill, borderRadius: 5,
          maxBarThickness: 24 },
        { label: 'Delivered', data: days.map(d => d.delivered), backgroundColor: palette.successFill, borderRadius: 5,
          maxBarThickness: 24 },
        { label: 'Read', data: days.map(d => d.read), backgroundColor: palette.infoFill, borderRadius: 5, maxBarThickness: 24 },
        {
          label: 'Failed / blocked',
          data: days.map(d => d.failed + d.blocked),
          backgroundColor: palette.dangerFill,
          borderRadius: 5,
          maxBarThickness: 24,
        },
      ],
    },
    options: baseOptions(palette, false),
  };
}

function rateChartConfig(days: readonly DailyPoint[], palette: ChartPalette): ChartConfiguration<'line'> {
  const pct = (num: number, denom: number) => (denom > 0 ? Math.round((num / denom) * 1000) / 10 : 0);
  return {
    type: 'line',
    data: {
      labels: days.map(d => formatShortDate(d.day)),
      datasets: [
        {
          label: 'Delivery rate %',
          data: days.map(d => pct(d.delivered, d.requested)),
          borderColor: palette.success,
          backgroundColor: withAlpha(palette.success, 0.14, palette.successFill),
          fill: true,
          tension: 0.3,
          pointRadius: 3.5,
        },
        {
          label: 'Read rate %',
          data: days.map(d => pct(d.read, d.delivered)),
          borderColor: palette.primary,
          backgroundColor: withAlpha(palette.primary, 0.12, palette.primaryFill),
          fill: true,
          tension: 0.3,
          pointRadius: 3.5,
        },
      ],
    },
    options: baseOptions(palette, true),
  };
}

function baseOptions(palette: ChartPalette, isPercent: boolean) {
  return {
    responsive: true,
    maintainAspectRatio: false,
    interaction: { mode: 'index' as const, intersect: false },
    plugins: {
      legend: {
        position: 'bottom' as const,
        labels: { usePointStyle: true, boxWidth: 8, color: palette.legendColor },
      },
      tooltip: {
        backgroundColor: palette.tooltipBg,
        titleColor: palette.tooltipText,
        bodyColor: palette.tooltipText,
        borderColor: palette.tooltipBorder,
        borderWidth: 1,
        padding: 10,
      },
    },
    scales: {
      x: { grid: { display: false }, ticks: { color: palette.tickColor, maxRotation: 0, autoSkip: true, maxTicksLimit: 10 } },
      y: {
        beginAtZero: true,
        suggestedMax: isPercent ? 100 : undefined,
        grid: { color: palette.gridColor },
        ticks: {
          color: palette.tickColor,
          precision: isPercent ? undefined : 0,
          callback: isPercent ? (value: string | number) => `${value}%` : undefined,
        },
      },
    },
  };
}

@Component({
  selector: 'mb-daily-activity-chart',
  templateUrl: './daily-activity-chart.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DailyActivityChart {
  private readonly theme = inject(SankravThemeService);
  private readonly doc = inject(DOCUMENT);
  private readonly destroyRef = inject(DestroyRef);

  readonly days = input.required<readonly DailyPoint[]>();
  readonly mode = signal<'volume' | 'rate'>('volume');
  readonly canvasRef = viewChild<ElementRef<HTMLCanvasElement>>('activityCanvas');
  private readonly palette = computed(() => resolveChartPalette(this.doc, this.theme.palette(), this.theme.isDark()));

  private chart: Chart | null = null;
  private activeType: 'bar' | 'line' | null = null;

  constructor() {
    effect(() => {
      const canvas = this.canvasRef()?.nativeElement;
      const rows = this.days();
      const palette = this.palette();
      const viewMode = this.mode();
      this.render(canvas, rows, palette, viewMode);
    });

    this.destroyRef.onDestroy(() => {
      this.chart?.destroy();
      this.chart = null;
    });
  }

  private render(
    canvas: HTMLCanvasElement | undefined,
    rows: readonly DailyPoint[],
    palette: ChartPalette,
    viewMode: 'volume' | 'rate',
  ): void {
    if (!canvas || !rows.length) {
      this.chart?.destroy();
      this.chart = null;
      this.activeType = null;
      return;
    }
    const nextType = viewMode === 'volume' ? 'bar' : 'line';
    const config: ChartConfiguration = viewMode === 'volume'
      ? volumeChartConfig(rows, palette)
      : rateChartConfig(rows, palette);
    if (this.chart && this.activeType === nextType) {
      this.chart.data = config.data;
      this.chart.options = config.options ?? {};
      this.chart.update('none');
      return;
    }
    this.chart?.destroy();
    try {
      const ctx = canvas.getContext('2d');
      this.chart = ctx ? new Chart(ctx, config) : null;
      this.activeType = this.chart ? nextType : null;
    } catch {
      this.chart = null;
      this.activeType = null;
    }
  }
}
