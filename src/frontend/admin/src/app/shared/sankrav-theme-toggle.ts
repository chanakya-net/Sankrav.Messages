import { ChangeDetectionStrategy, Component, computed, ElementRef, inject, signal, viewChild } from '@angular/core';
import { LucideMonitor, LucideMoon, LucideSun } from '@lucide/angular';
import { BrnToggleGroup, BrnToggleGroupItem, type ToggleValue } from '@spartan-ng/brain/toggle-group';
import {
  SANKRAV_PALETTES,
  SankravThemeService,
  type SankravPaletteId,
  type SankravResolvedTheme,
  type SankravThemePreference,
} from '../core/sankrav-theme.service';

interface SwatchTokens {
  readonly primary: string;
  readonly canvas: string;
  readonly border: string;
  readonly check: string;
}

interface SwatchOption extends SwatchTokens {
  readonly id: SankravPaletteId;
  readonly name: string;
}

const SWATCHES: Record<SankravPaletteId, Record<SankravResolvedTheme, SwatchTokens>> = {
  'sankrav-default': {
    light: { primary: '#00766b', canvas: '#f4f7f6', border: '#9bdad1', check: '#ffffff' },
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

@Component({
  selector: 'mb-theme-toggle',
  imports: [BrnToggleGroup, BrnToggleGroupItem, LucideMonitor, LucideMoon, LucideSun],
  templateUrl: './sankrav-theme-toggle.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: {
    class: 'sk-theme-anchor',
    '(document:click)': 'onDocumentClick($event)',
    '(document:keydown.escape)': 'close(true)',
  },
})
export class SankravThemeToggle {
  private readonly host = inject(ElementRef<HTMLElement>);
  readonly theme = inject(SankravThemeService);
  readonly open = signal(false);
  readonly trigger = viewChild<ElementRef<HTMLButtonElement>>('trigger');

  readonly modes: readonly { readonly value: SankravThemePreference; readonly label: string }[] = [
    { value: 'light', label: 'Light' },
    { value: 'dark', label: 'Dark' },
    { value: 'system', label: 'System' },
  ];

  readonly swatches = computed<readonly SwatchOption[]>(() => {
    const mode = this.theme.resolvedTheme();
    return SANKRAV_PALETTES.map(entry => ({
      id: entry.id,
      name: entry.name,
      ...SWATCHES[entry.id][mode],
    }));
  });

  readonly activePaletteName = computed(
    () => SANKRAV_PALETTES.find(entry => entry.id === this.theme.palette())?.name ?? SANKRAV_PALETTES[0].name,
  );

  toggle(): void {
    this.open.update(value => !value);
  }

  close(restoreFocus = false): void {
    if (!this.open()) return;
    this.open.set(false);
    if (restoreFocus) this.trigger()?.nativeElement.focus();
  }

  onDocumentClick(event: Event): void {
    const target = event.target;
    if (this.open() && target instanceof Node && !this.host.nativeElement.contains(target)) {
      this.open.set(false);
    }
  }

  onPaletteChange(next: ToggleValue<SankravPaletteId>): void {
    if (typeof next === 'string' && next !== this.theme.palette()) {
      this.theme.setPalette(next);
    }
  }

  onPaletteKeydown(event: KeyboardEvent): void {
    const group = event.currentTarget as HTMLElement | null;
    const buttons = Array.from(group?.querySelectorAll<HTMLButtonElement>('button') ?? []);
    const index = buttons.indexOf(event.target as HTMLButtonElement);
    if (index < 0 || !buttons.length) return;
    let next = -1;
    if (event.key === 'ArrowRight' || event.key === 'ArrowDown') next = (index + 1) % buttons.length;
    else if (event.key === 'ArrowLeft' || event.key === 'ArrowUp') next = (index - 1 + buttons.length) % buttons.length;
    else if (event.key === 'Home') next = 0;
    else if (event.key === 'End') next = buttons.length - 1;
    if (next < 0) return;
    event.preventDefault();
    buttons[next].focus();
    buttons[next].click();
  }
}
