import type { ChartConfiguration } from 'chart.js';
import { formatInrTick, parseInr, type ChartPalette } from '../../../shared/chart-palette';
import type { Allocation, Totals } from '../models';

export interface OverviewProductSummary {
  readonly applicationId: string;
  readonly stats: Totals;
  readonly balance?: Allocation;
}

const STAGE_KEYS: readonly (readonly [keyof Totals, string])[] = [
  ['requested', 'Requested'],
  ['accepted', 'Accepted'],
  ['sent', 'Sent'],
  ['delivered', 'Delivered'],
  ['read', 'Read'],
  ['failed', 'Failed'],
  ['blocked', 'Blocked'],
];

export function computePipelineStages(
  rows: readonly OverviewProductSummary[],
): readonly { readonly label: string; readonly count: number }[] {
  const result: { readonly label: string; readonly count: number }[] = [];
  for (const [key, label] of STAGE_KEYS) {
    let count = 0;
    for (const row of rows) count += row.stats[key];
    result.push({ label, count });
  }
  return result;
}

export function outcomesSignature(rows: readonly OverviewProductSummary[], mode: 'products' | 'funnel'): string {
  const parts: string[] = [mode];
  for (const r of rows) {
    parts.push(`${r.applicationId}:${r.stats.requested}:${r.stats.accepted}:${r.stats.sent}`
      + `:${r.stats.delivered}:${r.stats.read}:${r.stats.failed}:${r.stats.blocked}`);
  }
  return parts.join('|');
}

export function budgetsSignature(rows: readonly OverviewProductSummary[]): string {
  const parts: string[] = [];
  for (const r of rows) {
    parts.push(`${r.applicationId}:${r.balance?.settled}:${r.balance?.held}:${r.balance?.available}`);
  }
  return parts.join('|');
}

function barOptions(palette: ChartPalette, showLegend: boolean, currency: boolean): ChartConfiguration<'bar'>['options'] {
  return {
    responsive: true,
    maintainAspectRatio: false,
    animation: false,
    interaction: { mode: 'index', intersect: false },
    plugins: {
      legend: {
        display: showLegend,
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
      },
    },
    scales: {
      x: { grid: { display: false }, ticks: { color: palette.tickColor, maxRotation: 0 } },
      y: {
        beginAtZero: true,
        grid: { color: palette.gridColor },
        ticks: {
          color: palette.tickColor,
          precision: currency ? undefined : 0,
          callback: currency ? value => formatInrTick(value) : undefined,
        },
      },
    },
  };
}

export function outcomeConfig(
  rows: readonly OverviewProductSummary[],
  mode: 'products' | 'funnel',
  palette: ChartPalette,
): ChartConfiguration<'bar'> {
  if (mode === 'funnel') {
    const stages = computePipelineStages(rows);
    return {
      type: 'bar',
      data: {
        labels: stages.map(s => s.label),
        datasets: [{
          label: 'Messages',
          data: stages.map(s => s.count),
          backgroundColor: [
            palette.primaryFill, palette.infoFill, palette.infoFill,
            palette.successFill, palette.successFill, palette.dangerFill, palette.warnFill,
          ],
          borderRadius: 6,
          maxBarThickness: 32,
        }],
      },
      options: barOptions(palette, false, false),
    };
  }
  const labels: string[] = [];
  const requested: number[] = [];
  const delivered: number[] = [];
  const read: number[] = [];
  const issues: number[] = [];
  for (const r of rows) {
    labels.push(r.applicationId);
    requested.push(r.stats.requested);
    delivered.push(r.stats.delivered);
    read.push(r.stats.read);
    issues.push(r.stats.failed + r.stats.blocked);
  }
  return {
    type: 'bar',
    data: {
      labels,
      datasets: [
        { label: 'Requested', data: requested, backgroundColor: palette.primaryFill, borderRadius: 5, maxBarThickness: 24 },
        { label: 'Delivered', data: delivered, backgroundColor: palette.successFill, borderRadius: 5, maxBarThickness: 24 },
        { label: 'Read', data: read, backgroundColor: palette.infoFill, borderRadius: 5, maxBarThickness: 24 },
        { label: 'Failed / blocked', data: issues, backgroundColor: palette.dangerFill, borderRadius: 5, maxBarThickness: 24 },
      ],
    },
    options: barOptions(palette, true, false),
  };
}

export function budgetConfig(rows: readonly OverviewProductSummary[], palette: ChartPalette): ChartConfiguration<'bar'> {
  const labels: string[] = [];
  const settled: number[] = [];
  const held: number[] = [];
  const available: number[] = [];
  for (const row of rows) {
    if (!row.balance) continue;
    labels.push(row.applicationId);
    settled.push(parseInr(row.balance.settled));
    held.push(parseInr(row.balance.held));
    available.push(parseInr(row.balance.available));
  }
  return {
    type: 'bar',
    data: {
      labels,
      datasets: [
        { label: 'Settled', data: settled, backgroundColor: palette.primaryFill, borderRadius: 4, maxBarThickness: 28 },
        { label: 'Held', data: held, backgroundColor: palette.warnFill, borderRadius: 4, maxBarThickness: 28 },
        { label: 'Available', data: available, backgroundColor: palette.successFill, borderRadius: 4, maxBarThickness: 28 },
      ],
    },
    options: {
      ...barOptions(palette, true, true),
      indexAxis: 'y',
      scales: {
        x: {
          stacked: true,
          beginAtZero: true,
          grid: { color: palette.gridColor },
          ticks: { color: palette.tickColor, callback: value => formatInrTick(value) },
        },
        y: { stacked: true, grid: { display: false }, ticks: { color: palette.tickColor } },
      },
    },
  };
}
