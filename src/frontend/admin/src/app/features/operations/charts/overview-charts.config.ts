import type { ChartConfiguration } from 'chart.js';
import { formatInrTick, parseInr, type ChartPalette } from '../../../shared/chart-palette';
import type { Allocation, Totals } from '../models';

export interface OverviewProductSummary {
  readonly applicationId: string;
  readonly stats: Totals;
  readonly balance?: Allocation;
}

function barOptions(palette: ChartPalette, showLegend: boolean, currency: boolean): ChartConfiguration<'bar'>['options'] {
  return {
    responsive: true,
    maintainAspectRatio: false,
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
    const sum = (key: keyof Totals) => rows.reduce((acc, row) => acc + row.stats[key], 0);
    return {
      type: 'bar',
      data: {
        labels: ['Requested', 'Accepted', 'Sent', 'Delivered', 'Read', 'Failed', 'Blocked'],
        datasets: [{
          label: 'Messages',
          data: [sum('requested'), sum('accepted'), sum('sent'), sum('delivered'), sum('read'), sum('failed'), sum('blocked')],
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
  return {
    type: 'bar',
    data: {
      labels: rows.map(row => row.applicationId),
      datasets: [
        { label: 'Requested', data: rows.map(r => r.stats.requested), backgroundColor: palette.primaryFill,
          borderRadius: 5, maxBarThickness: 24 },
        { label: 'Delivered', data: rows.map(r => r.stats.delivered), backgroundColor: palette.successFill,
          borderRadius: 5, maxBarThickness: 24 },
        { label: 'Read', data: rows.map(r => r.stats.read), backgroundColor: palette.infoFill,
          borderRadius: 5, maxBarThickness: 24 },
        { label: 'Failed / blocked', data: rows.map(r => r.stats.failed + r.stats.blocked),
          backgroundColor: palette.dangerFill, borderRadius: 5, maxBarThickness: 24 },
      ],
    },
    options: barOptions(palette, true, false),
  };
}

export function budgetConfig(rows: readonly OverviewProductSummary[], palette: ChartPalette): ChartConfiguration<'bar'> {
  const funded = rows.filter(row => !!row.balance);
  return {
    type: 'bar',
    data: {
      labels: funded.map(row => row.applicationId),
      datasets: [
        { label: 'Settled', data: funded.map(r => parseInr(r.balance?.settled)), backgroundColor: palette.primaryFill,
          borderRadius: 4, maxBarThickness: 28 },
        { label: 'Held', data: funded.map(r => parseInr(r.balance?.held)), backgroundColor: palette.warnFill,
          borderRadius: 4, maxBarThickness: 28 },
        { label: 'Available', data: funded.map(r => parseInr(r.balance?.available)), backgroundColor: palette.successFill,
          borderRadius: 4, maxBarThickness: 28 },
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
