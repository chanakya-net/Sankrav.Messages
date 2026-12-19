import { DOCUMENT } from '@angular/common';
import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';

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

export const SANKRAV_DEFAULT_PALETTE: SankravPaletteId = 'sankrav-default';
export const SANKRAV_THEME_STORAGE_KEY = 'sankrav.theme.v1';
export const SANKRAV_PALETTE_STORAGE_KEY = 'sankrav.messages.palette.v1';

const PALETTE_CANVASES: Record<SankravPaletteId, Record<SankravResolvedTheme, string>> = {
  'sankrav-default': { light: '#f4f7f6', dark: '#0c1213' },
  terracotta: { light: '#f7f7f5', dark: '#0f1115' },
  'indigo-ink': { light: '#f1f2f7', dark: '#1a1b29' },
  cobalt: { light: '#edf2fc', dark: '#10192b' },
  graphite: { light: '#eaecef', dark: '#121315' },
};

const PALETTE_IDS: ReadonlySet<string> = new Set(SANKRAV_PALETTES.map(entry => entry.id));

function isPreference(value: unknown): value is SankravThemePreference {
  return value === 'system' || value === 'light' || value === 'dark';
}

function isPaletteId(value: unknown): value is SankravPaletteId {
  return typeof value === 'string' && PALETTE_IDS.has(value);
}

@Injectable({ providedIn: 'root' })
export class SankravThemeService {
  private readonly document = inject(DOCUMENT);
  private readonly destroyRef = inject(DestroyRef);

  private readonly preferenceSignal = signal<SankravThemePreference>(this.readPreference());
  private readonly paletteSignal = signal<SankravPaletteId>(this.readPalette());
  private readonly systemDarkSignal = signal<boolean>(this.readSystemDark());

  readonly preference = this.preferenceSignal.asReadonly();
  readonly palette = this.paletteSignal.asReadonly();
  readonly resolvedTheme = computed<SankravResolvedTheme>(() => {
    const pref = this.preferenceSignal();
    return pref === 'system' ? (this.systemDarkSignal() ? 'dark' : 'light') : pref;
  });
  readonly isDark = computed(() => this.resolvedTheme() === 'dark');

  constructor() {
    this.applyTheme(this.resolvedTheme(), this.paletteSignal());
    this.listenToEnvironment();
  }

  setPreference(preference: SankravThemePreference): void {
    const next = isPreference(preference) ? preference : 'system';
    this.preferenceSignal.set(next);
    this.writeStorage(SANKRAV_THEME_STORAGE_KEY, next);
    this.applyTheme(this.resolvedTheme(), this.paletteSignal());
  }

  setPalette(palette: SankravPaletteId): void {
    const next = isPaletteId(palette) ? palette : SANKRAV_DEFAULT_PALETTE;
    this.paletteSignal.set(next);
    this.writeStorage(SANKRAV_PALETTE_STORAGE_KEY, next);
    this.applyTheme(this.resolvedTheme(), next);
  }

  cyclePreference(): SankravThemePreference {
    const current = this.preferenceSignal();
    const next: SankravThemePreference = current === 'system' ? 'light' : current === 'light' ? 'dark' : 'system';
    this.setPreference(next);
    return next;
  }

  private readStorage(key: string): string | null {
    try {
      return this.document.defaultView?.localStorage?.getItem(key) ?? null;
    } catch {
      return null;
    }
  }

  private writeStorage(key: string, value: string): void {
    try {
      this.document.defaultView?.localStorage?.setItem(key, value);
    } catch {
      // Ignore storage errors in restricted browsing modes.
    }
  }

  private readPreference(): SankravThemePreference {
    const value = this.readStorage(SANKRAV_THEME_STORAGE_KEY);
    return isPreference(value) ? value : 'system';
  }

  private readPalette(): SankravPaletteId {
    const value = this.readStorage(SANKRAV_PALETTE_STORAGE_KEY);
    return isPaletteId(value) ? value : SANKRAV_DEFAULT_PALETTE;
  }

  private readSystemDark(): boolean {
    const win = this.document.defaultView;
    return !!win && typeof win.matchMedia === 'function' && win.matchMedia('(prefers-color-scheme: dark)').matches;
  }

  private listenToEnvironment(): void {
    const win = this.document.defaultView;
    if (!win) return;
    if (typeof win.matchMedia === 'function') {
      const query = win.matchMedia('(prefers-color-scheme: dark)');
      const onMedia = (event: MediaQueryListEvent) => {
        this.systemDarkSignal.set(event.matches);
        this.applyTheme(this.resolvedTheme(), this.paletteSignal());
      };
      query.addEventListener('change', onMedia);
      this.destroyRef.onDestroy(() => query.removeEventListener('change', onMedia));
    }
    const onStorage = (event: StorageEvent) => {
      if (event.key === null || event.key === SANKRAV_THEME_STORAGE_KEY || event.key === SANKRAV_PALETTE_STORAGE_KEY) {
        this.preferenceSignal.set(this.readPreference());
        this.paletteSignal.set(this.readPalette());
        this.applyTheme(this.resolvedTheme(), this.paletteSignal());
      }
    };
    win.addEventListener('storage', onStorage);
    this.destroyRef.onDestroy(() => win.removeEventListener('storage', onStorage));
  }

  private applyTheme(resolved: SankravResolvedTheme, palette: SankravPaletteId): void {
    const root = this.document.documentElement;
    if (!root) return;
    root.dataset['theme'] = resolved;
    root.dataset['palette'] = palette;
    root.classList.toggle('dark', resolved === 'dark');
    root.style.colorScheme = resolved;
    const canvas = PALETTE_CANVASES[palette][resolved];
    root.style.setProperty('--sk-startup-canvas', canvas);
    const meta = this.document.querySelector('meta[name="theme-color"]:not([media])');
    if (meta) meta.setAttribute('content', canvas);
  }
}
