import type { ChartConfiguration } from 'chart.js';
import { formatShortDate, withAlpha, type ChartPalette } from '../../../shared/chart-palette';
import { hasMultiAttempt } from '../metrics';
import type { Totals } from '../models';

export interface DailyPoint extends Totals {
  readonly day: string;
}

function baseOptions(palette: ChartPalette, isPercent: boolean) {
  return {
    responsive: true,
    maintainAspectRatio: false,
    animation: false as const,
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

export function volumeChartConfig(days: readonly DailyPoint[], palette: ChartPalette): ChartConfiguration<'bar'> {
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

export function ratePercent(num: number, denom: number): number | null {
  return denom > 0 && num >= 0 && num <= denom ? Math.round((num / denom) * 1000) / 10 : null;
}

export function dailyDeliveryRate(day: DailyPoint): number | null {
  return hasMultiAttempt(day) ? null : ratePercent(day.delivered, day.requested);
}

export function rateChartConfig(days: readonly DailyPoint[], palette: ChartPalette): ChartConfiguration<'line'> {
  return {
    type: 'line',
    data: {
      labels: days.map(d => formatShortDate(d.day)),
      datasets: [
        {
          label: 'Delivery rate %',
          data: days.map(d => dailyDeliveryRate(d)),
          borderColor: palette.success,
          backgroundColor: withAlpha(palette.success, 0.14, palette.successFill),
          fill: true,
          spanGaps: false,
          tension: 0.3,
          pointRadius: 3.5,
        },
        {
          label: 'Read rate %',
          data: days.map(d => ratePercent(d.read, d.delivered)),
          borderColor: palette.info,
          backgroundColor: withAlpha(palette.info, 0.1, palette.infoFill),
          borderDash: [5, 4],
          fill: false,
          spanGaps: false,
          tension: 0.3,
          pointRadius: 3,
        },
      ],
    },
    options: baseOptions(palette, true),
  };
}
