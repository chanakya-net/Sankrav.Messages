import { DOCUMENT } from '@angular/common';
import { TestBed } from '@angular/core/testing';
import {
  SANKRAV_DEFAULT_PALETTE,
  SANKRAV_PALETTE_STORAGE_KEY,
  SANKRAV_THEME_STORAGE_KEY,
  SankravThemeService,
} from './sankrav-theme.service';

describe('SankravThemeService', () => {
  beforeEach(() => {
    TestBed.resetTestingModule();
    const doc = TestBed.inject(DOCUMENT);
    doc.documentElement.removeAttribute('data-theme');
    doc.documentElement.removeAttribute('data-palette');
    doc.documentElement.classList.remove('dark');
    try {
      doc.defaultView?.localStorage?.clear();
    } catch {
      // Ignore environments without writable localStorage.
    }
  });

  it('defaults to system preference and sankrav-default palette', () => {
    const service = TestBed.inject(SankravThemeService);
    const doc = TestBed.inject(DOCUMENT);
    expect(service.preference()).toBe('system');
    expect(service.palette()).toBe(SANKRAV_DEFAULT_PALETTE);
    expect(doc.documentElement.dataset['palette']).toBe('sankrav-default');
  });

  it('applies dark mode and palette selection to document root and storage', () => {
    const store = new Map<string, string>();
    const doc = TestBed.inject(DOCUMENT);
    Object.defineProperty(doc.defaultView, 'localStorage', {
      configurable: true,
      value: {
        getItem: (key: string) => store.get(key) ?? null,
        setItem: (key: string, value: string) => store.set(key, value),
        clear: () => store.clear(),
      },
    });
    const service = TestBed.inject(SankravThemeService);
    service.setPreference('dark');
    service.setPalette('terracotta');
    expect(service.isDark()).toBe(true);
    expect(doc.documentElement.dataset['theme']).toBe('dark');
    expect(doc.documentElement.dataset['palette']).toBe('terracotta');
    expect(doc.documentElement.classList.contains('dark')).toBe(true);
    expect(store.get(SANKRAV_THEME_STORAGE_KEY)).toBe('dark');
    expect(store.get(SANKRAV_PALETTE_STORAGE_KEY)).toBe('terracotta');
  });
});
