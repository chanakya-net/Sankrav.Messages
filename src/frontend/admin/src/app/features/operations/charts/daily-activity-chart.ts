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
import { resolveChartPalette, type ChartPalette } from '../../../shared/chart-palette';
import { dailyDeliveryRate, rateChartConfig, ratePercent, volumeChartConfig, type DailyPoint } from './daily-activity-chart.config';
import { hasMultiAttempt } from '../metrics';

export type { DailyPoint };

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
  readonly eventBasis = input(false);
  readonly mode = signal<'volume' | 'rate'>('volume');
  readonly effectiveMode = computed<'volume' | 'rate'>(() => (this.eventBasis() ? 'volume' : this.mode()));
  readonly tableOpen = signal(false);
  readonly canvasRef = viewChild<ElementRef<HTMLCanvasElement>>('activityCanvas');
  private readonly paletteKey = computed(() => `${this.theme.palette()}:${this.theme.isDark()}`);
  private readonly palette = computed(() => resolveChartPalette(this.doc, this.theme.palette(), this.theme.isDark()));

  readonly rateRows = computed(() =>
    this.days().map(d => ({
      day: d.day,
      delivery: dailyDeliveryRate(d),
      read: ratePercent(d.read, d.delivered),
    })),
  );

  readonly chartSummary = computed(() => {
    const list = this.days();
    let totalReq = 0;
    let totalDel = 0;
    let totalRead = 0;
    let multiAttempt = false;
    for (const d of list) {
      totalReq += d.requested;
      totalDel += d.delivered;
      totalRead += d.read;
      if (hasMultiAttempt(d)) multiAttempt = true;
    }
    if (this.eventBasis()) {
      return `Event-date activity across ${list.length} business days: `
        + `${totalDel} delivered, ${totalRead} read, ${totalReq} requested.`;
    }
    if (this.effectiveMode() === 'rate') {
      const dRate = multiAttempt ? null : ratePercent(totalDel, totalReq);
      const rRate = ratePercent(totalRead, totalDel);
      const dLabel = dRate == null ? (multiAttempt ? 'unavailable (multiple attempts)' : 'unavailable') : dRate + '%';
      return `Daily delivery and read rates across ${list.length} business days: `
        + `delivery ${dLabel}, read ${rRate == null ? 'unavailable' : rRate + '%'}.`;
    }
    if (multiAttempt) {
      return `Daily volume across ${list.length} business days: ${totalDel} attempt deliveries across ${totalReq} requests.`;
    }
    return `Daily volume across ${list.length} business days: ${totalDel} of ${totalReq} messages delivered.`;
  });

  private chart: Chart | null = null;
  private activeType: 'bar' | 'line' | null = null;
  private lastKey = '';

  constructor() {
    effect(() => {
      const canvas = this.canvasRef()?.nativeElement;
      const rows = this.days();
      const viewMode = this.effectiveMode();
      const key = rows.length ? `${this.paletteKey()}|${viewMode}|${this.rowsSignature(rows)}` : '';
      if (key === this.lastKey && this.chart) return;
      this.lastKey = key;
      this.render(canvas, rows, this.palette(), viewMode);
    });

    this.destroyRef.onDestroy(() => {
      this.chart?.destroy();
      this.chart = null;
    });
  }

  onTableToggle(event: Event): void {
    this.tableOpen.set(event.target instanceof HTMLDetailsElement && event.target.open);
  }

  private rowsSignature(rows: readonly DailyPoint[]): string {
    return rows.map(
      d => `${d.day}:${d.requested}:${d.accepted}:${d.sent}:${d.delivered}:${d.read}:${d.failed}:${d.blocked}:${d.retries}`,
    ).join(',');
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
