import { DOCUMENT } from '@angular/common';
import { TestBed } from '@angular/core/testing';
import { SANKRAV_SWATCHES } from './sankrav-theme-palettes';
import {
  SANKRAV_DEFAULT_PALETTE,
  SANKRAV_PALETTES,
  SANKRAV_PALETTE_STORAGE_KEY,
  SANKRAV_THEME_STORAGE_KEY,
  SankravThemeService,
} from './sankrav-theme.service';

function stubStorage(doc: Document, store = new Map<string, string>(), fail = false) {
  Object.defineProperty(doc.defaultView, 'localStorage', {
    configurable: true,
    value: {
      getItem: (key: string) => {
        if (fail) throw new Error('denied');
        return store.get(key) ?? null;
      },
      setItem: (key: string, value: string) => {
        if (fail) throw new Error('denied');
        store.set(key, value);
      },
      clear: () => store.clear(),
    },
  });
  return store;
}

describe('SankravThemeService', () => {
  beforeEach(() => {
    TestBed.resetTestingModule();
    const doc = TestBed.inject(DOCUMENT);
    doc.documentElement.removeAttribute('data-theme');
    doc.documentElement.removeAttribute('data-palette');
    doc.documentElement.classList.remove('dark');
    stubStorage(doc);
  });

  it('defaults to system preference and sankrav-default palette', () => {
    const service = TestBed.inject(SankravThemeService);
    const doc = TestBed.inject(DOCUMENT);
    expect(service.preference()).toBe('system');
    expect(service.palette()).toBe(SANKRAV_DEFAULT_PALETTE);
    expect(doc.documentElement.dataset['palette']).toBe('sankrav-default');
  });

  it('applies all 5 palettes across light and dark modes without inline color-scheme override', () => {
    const doc = TestBed.inject(DOCUMENT);
    const store = stubStorage(doc);
    const service = TestBed.inject(SankravThemeService);
    for (const mode of ['light', 'dark'] as const) {
      service.setPreference(mode);
      for (const palette of SANKRAV_PALETTES) {
        service.setPalette(palette.id);
        expect(service.isDark()).toBe(mode === 'dark');
        expect(doc.documentElement.dataset['theme']).toBe(mode);
        expect(doc.documentElement.dataset['palette']).toBe(palette.id);
        expect(doc.documentElement.classList.contains('dark')).toBe(mode === 'dark');
        expect(doc.documentElement.style.colorScheme).toBe('');
        expect(doc.documentElement.style.getPropertyValue('--sk-startup-canvas')).toBe(SANKRAV_SWATCHES[palette.id][mode].canvas);
        expect(store.get(SANKRAV_THEME_STORAGE_KEY)).toBe(mode);
        expect(store.get(SANKRAV_PALETTE_STORAGE_KEY)).toBe(palette.id);
      }
    }
  });

  it('falls back safely on invalid or unreadable storage and syncs across tabs', () => {
    const doc = TestBed.inject(DOCUMENT);
    const store = stubStorage(doc, new Map([
      [SANKRAV_THEME_STORAGE_KEY, 'invalid-mode'],
      [SANKRAV_PALETTE_STORAGE_KEY, 'unknown-palette'],
    ]));
    const service = TestBed.inject(SankravThemeService);
    expect(service.preference()).toBe('system');
    expect(service.palette()).toBe(SANKRAV_DEFAULT_PALETTE);

    store.set(SANKRAV_THEME_STORAGE_KEY, 'dark');
    store.set(SANKRAV_PALETTE_STORAGE_KEY, 'cobalt');
    doc.defaultView?.dispatchEvent(new StorageEvent('storage', { key: SANKRAV_PALETTE_STORAGE_KEY }));
    expect(service.isDark()).toBe(true);
    expect(service.palette()).toBe('cobalt');

    stubStorage(doc, new Map(), true);
    expect(() => service.setPreference('light')).not.toThrow();
    expect(service.preference()).toBe('light');
  });

  it('cycles theme preferences in order: system -> light -> dark -> system', () => {
    const service = TestBed.inject(SankravThemeService);
    expect(service.cyclePreference()).toBe('light');
    expect(service.cyclePreference()).toBe('dark');
    expect(service.cyclePreference()).toBe('system');
  });
});
