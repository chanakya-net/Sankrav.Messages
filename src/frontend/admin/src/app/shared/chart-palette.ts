import type { SankravPaletteId } from '../core/sankrav-theme.service';

export interface ChartPalette {
  readonly primary: string;
  readonly primaryFill: string;
  readonly success: string;
  readonly successFill: string;
  readonly info: string;
  readonly infoFill: string;
  readonly warn: string;
  readonly warnFill: string;
  readonly danger: string;
  readonly dangerFill: string;
  readonly neutralFill: string;
  readonly neutralBorder: string;
  readonly tickColor: string;
  readonly legendColor: string;
  readonly gridColor: string;
  readonly tooltipBg: string;
  readonly tooltipText: string;
  readonly tooltipBorder: string;
}

const SECONDARY_SUCCESS: Record<SankravPaletteId, { light: string; dark: string }> = {
  'sankrav-default': { light: '#15803d', dark: '#4ade80' },
  terracotta: { light: '#047857', dark: '#34d399' },
  'indigo-ink': { light: '#0d9488', dark: '#5eead4' },
  cobalt: { light: '#047857', dark: '#34d399' },
  graphite: { light: '#0d9488', dark: '#5eead4' },
};

const SECONDARY_INFO: Record<SankravPaletteId, { light: string; dark: string }> = {
  'sankrav-default': { light: '#1d4ed8', dark: '#60a5fa' },
  terracotta: { light: '#1d4ed8', dark: '#60a5fa' },
  'indigo-ink': { light: '#0369a1', dark: '#38bdf8' },
  cobalt: { light: '#0e7490', dark: '#22d3ee' },
  graphite: { light: '#1d4ed8', dark: '#60a5fa' },
};

const BASE_FALLBACKS = {
  light: {
    primary: '#00766b', info: '#1d4ed8', warn: '#b45309', danger: '#be123c',
    ink: '#131c1d', surface: '#ffffff', border: '#c0cfcc',
    fillAlpha: 0.86, infoAlpha: 0.8, neutralAlpha: 0.55, gridAlpha: 0.08,
  },
  dark: {
    primary: '#53dcc6', info: '#60a5fa', warn: '#f59e0b', danger: '#f43f5e',
    ink: '#f1f6f5', surface: '#131b1d', border: '#34464b',
    fillAlpha: 0.88, infoAlpha: 0.82, neutralAlpha: 0.45, gridAlpha: 0.12,
  },
} as const;

function parseChannels(color: string): readonly [number, number, number] | null {
  const trimmed = color.trim();
  const hex = /^#([0-9a-f]{3}|[0-9a-f]{6})$/i.exec(trimmed);
  if (hex) {
    const raw = hex[1];
    const full = raw.length === 3 ? raw.split('').map(c => c + c).join('') : raw;
    return [parseInt(full.slice(0, 2), 16), parseInt(full.slice(2, 4), 16), parseInt(full.slice(4, 6), 16)];
  }
  const rgb = /^rgba?\(\s*(\d{1,3})\s*,\s*(\d{1,3})\s*,\s*(\d{1,3})/.exec(trimmed);
  return rgb ? [Number(rgb[1]), Number(rgb[2]), Number(rgb[3])] : null;
}

export function withAlpha(color: string, alpha: number, fallback: string): string {
  const ch = parseChannels(color);
  return ch ? `rgba(${ch[0]}, ${ch[1]}, ${ch[2]}, ${alpha})` : fallback;
}

export function resolveChartPalette(doc: Document, paletteId: SankravPaletteId, isDark: boolean): ChartPalette {
  const mode = isDark ? 'dark' : 'light';
  const base = BASE_FALLBACKS[mode];
  const styles = doc.defaultView?.getComputedStyle(doc.documentElement);
  const read = (token: string, fallback: string) => styles?.getPropertyValue(token).trim() || fallback;

  const primary = read('--sk-primary', base.primary);
  const success = SECONDARY_SUCCESS[paletteId][mode];
  const info = SECONDARY_INFO[paletteId][mode];
  const warn = read('--sk-warn', base.warn);
  const danger = read('--sk-danger', base.danger);
  const ink = read('--sk-ink', base.ink);
  const surface = read('--sk-surface', base.surface);
  const border = read('--sk-border-strong', base.border);

  return {
    primary,
    primaryFill: withAlpha(primary, base.fillAlpha, primary),
    success,
    successFill: withAlpha(success, 0.85, success),
    info,
    infoFill: withAlpha(info, base.infoAlpha, info),
    warn,
    warnFill: withAlpha(warn, 0.85, warn),
    danger,
    dangerFill: withAlpha(danger, 0.85, danger),
    neutralFill: withAlpha(border, base.neutralAlpha, border),
    neutralBorder: border,
    tickColor: withAlpha(ink, 0.72, ink),
    legendColor: ink,
    gridColor: withAlpha(ink, base.gridAlpha, 'rgba(128,128,128,0.12)'),
    tooltipBg: surface,
    tooltipText: ink,
    tooltipBorder: border,
  };
}

export function parseInr(value?: string | null): number {
  if (!value) return 0;
  const parsed = Number(value);
  return Number.isFinite(parsed) ? parsed : 0;
}

const inrCompact = new Intl.NumberFormat('en-IN', {
  style: 'currency',
  currency: 'INR',
  maximumFractionDigits: 2,
});

export function formatInrTick(value: string | number): string {
  const num = typeof value === 'number' ? value : Number(value);
  return inrCompact.format(Number.isFinite(num) ? num : 0);
}

export function prefersReducedMotion(doc: Document): boolean {
  const win = doc.defaultView;
  return !!win && typeof win.matchMedia === 'function' && win.matchMedia('(prefers-reduced-motion: reduce)').matches;
}

export function formatShortDate(day: string): string {
  const parsed = new Date(`${day}T00:00:00`);
  if (Number.isNaN(parsed.getTime())) return day;
  return parsed.toLocaleDateString('en-IN', { day: 'numeric', month: 'short' });
}
