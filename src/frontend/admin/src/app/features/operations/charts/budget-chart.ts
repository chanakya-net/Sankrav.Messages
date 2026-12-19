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
import { formatInrTick, parseInr, resolveChartPalette } from '../../../shared/chart-palette';
import type { Allocation } from '../models';

Chart.register(DoughnutController, ArcElement, Legend, Tooltip);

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
  private readonly palette = computed(() => resolveChartPalette(this.doc, this.theme.palette(), this.theme.isDark()));

  readonly hasLimit = computed(() => parseInr(this.allocation()?.limit) > 0);
  private chart: Chart<'doughnut'> | null = null;

  constructor() {
    effect(() => {
      const canvas = this.canvasRef()?.nativeElement;
      const period = this.allocation();
      const palette = this.palette();
      const settled = parseInr(period?.settled);
      const held = parseInr(period?.held);
      const available = Math.max(0, parseInr(period?.available));

      if (!canvas || !period || settled + held + available <= 0) {
        this.chart?.destroy();
        this.chart = null;
        return;
      }

      const config: ChartConfiguration<'doughnut'> = {
        type: 'doughnut',
        data: {
          labels: ['Settled', 'Held', 'Available'],
          datasets: [{
            data: [settled, held, available],
            backgroundColor: [palette.primaryFill, palette.warnFill, palette.successFill],
            borderColor: palette.tooltipBg,
            borderWidth: 2,
          }],
        },
        options: {
          responsive: true,
          maintainAspectRatio: false,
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
    });

    this.destroyRef.onDestroy(() => {
      this.chart?.destroy();
      this.chart = null;
    });
  }
}
