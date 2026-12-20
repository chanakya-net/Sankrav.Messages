import { DOCUMENT } from '@angular/common';
import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';
import {
  SANKRAV_DEFAULT_PALETTE,
  SANKRAV_PALETTES,
  SANKRAV_PALETTE_STORAGE_KEY,
  SANKRAV_SWATCHES,
  SANKRAV_THEME_STORAGE_KEY,
  type SankravPaletteId,
  type SankravResolvedTheme,
  type SankravThemePreference,
} from './sankrav-theme-palettes';

export {
  SANKRAV_DEFAULT_PALETTE,
  SANKRAV_PALETTES,
  SANKRAV_PALETTE_STORAGE_KEY,
  SANKRAV_THEME_STORAGE_KEY,
  type SankravPaletteId,
  type SankravResolvedTheme,
  type SankravThemePreference,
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
    root.style.removeProperty('color-scheme');
    const canvas = SANKRAV_SWATCHES[palette][resolved].canvas;
    root.style.setProperty('--sk-startup-canvas', canvas);
    const meta = this.document.querySelector('meta[name="theme-color"]:not([media])');
    if (meta) meta.setAttribute('content', canvas);
  }
}
