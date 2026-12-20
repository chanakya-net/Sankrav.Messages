export type SankravThemePreference = 'system' | 'light' | 'dark';
export type SankravResolvedTheme = 'light' | 'dark';

export const SANKRAV_PALETTES = Object.freeze([
  Object.freeze({ id: 'sankrav-default', name: 'Sankrav Messages' } as const),
  Object.freeze({ id: 'terracotta', name: 'Terracotta' } as const),
  Object.freeze({ id: 'indigo-ink', name: 'Indigo Ink' } as const),
  Object.freeze({ id: 'cobalt', name: 'Cobalt' } as const),
  Object.freeze({ id: 'graphite', name: 'Graphite' } as const),
] as const);

export type SankravPaletteId = (typeof SANKRAV_PALETTES)[number]['id'];

export interface SankravSwatchTokens {
  readonly primary: string;
  readonly canvas: string;
  readonly border: string;
  readonly check: string;
}

export const SANKRAV_DEFAULT_PALETTE: SankravPaletteId = 'sankrav-default';
export const SANKRAV_THEME_STORAGE_KEY = 'sankrav.theme.v1';
export const SANKRAV_PALETTE_STORAGE_KEY = 'sankrav.messages.palette.v1';

export const SANKRAV_SWATCHES: Record<SankravPaletteId, Record<SankravResolvedTheme, SankravSwatchTokens>> = {
  'sankrav-default': {
    light: { primary: '#00766b', canvas: '#f4f6f5', border: '#9bdad1', check: '#ffffff' },
    dark: { primary: '#53dcc6', canvas: '#0c1213', border: '#34464b', check: '#08201e' },
  },
  terracotta: {
    light: { primary: '#c2410c', canvas: '#f7f7f5', border: '#cdc9bf', check: '#ffffff' },
    dark: { primary: '#e57a54', canvas: '#0f1115', border: '#37404f', check: '#180e0a' },
  },
  'indigo-ink': {
    light: { primary: '#504c8c', canvas: '#f1f2f7', border: '#b8bad0', check: '#ffffff' },
    dark: { primary: '#b7b1ed', canvas: '#1a1b29', border: '#4b4f70', check: '#1a1b29' },
  },
  cobalt: {
    light: { primary: '#2452b5', canvas: '#edf2fc', border: '#a7bce0', check: '#ffffff' },
    dark: { primary: '#93b4ff', canvas: '#10192b', border: '#3c507c', check: '#10192b' },
  },
  graphite: {
    light: { primary: '#353a43', canvas: '#eaecef', border: '#aeb3bc', check: '#ffffff' },
    dark: { primary: '#e2e3e5', canvas: '#121315', border: '#4d5159', check: '#121315' },
  },
};
