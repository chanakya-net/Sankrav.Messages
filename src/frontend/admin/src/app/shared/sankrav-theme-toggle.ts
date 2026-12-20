import {
  afterRenderEffect,
  ChangeDetectionStrategy,
  Component,
  computed,
  ElementRef,
  inject,
  signal,
  viewChild,
} from '@angular/core';
import { LucideMonitor, LucideMoon, LucideSun } from '@lucide/angular';
import { BrnToggleGroup, BrnToggleGroupItem, type ToggleValue } from '@spartan-ng/brain/toggle-group';
import {
  SANKRAV_PALETTES,
  SANKRAV_SWATCHES,
  type SankravPaletteId,
  type SankravSwatchTokens,
  type SankravThemePreference,
} from '../core/sankrav-theme-palettes';
import { SankravThemeService } from '../core/sankrav-theme.service';

interface SwatchOption extends SankravSwatchTokens {
  readonly id: SankravPaletteId;
  readonly name: string;
}

@Component({
  selector: 'mb-theme-toggle',
  imports: [BrnToggleGroup, BrnToggleGroupItem, LucideMonitor, LucideMoon, LucideSun],
  templateUrl: './sankrav-theme-toggle.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: {
    class: 'sk-theme-anchor',
    '(document:click)': 'onDocumentClick($event)',
    '(document:keydown.escape)': 'close(true)',
    '(focusout)': 'onFocusOut($event)',
  },
})
export class SankravThemeToggle {
  private readonly host = inject(ElementRef<HTMLElement>);
  readonly theme = inject(SankravThemeService);
  readonly open = signal(false);
  readonly trigger = viewChild<ElementRef<HTMLButtonElement>>('trigger');
  readonly popover = viewChild<ElementRef<HTMLElement>>('popover');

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
      ...SANKRAV_SWATCHES[entry.id][mode],
    }));
  });

  readonly activePaletteName = computed(
    () => SANKRAV_PALETTES.find(entry => entry.id === this.theme.palette())?.name ?? SANKRAV_PALETTES[0].name,
  );

  constructor() {
    afterRenderEffect(() => {
      if (!this.open()) return;
      const first = this.popover()?.nativeElement.querySelector<HTMLButtonElement>('button[aria-pressed="true"], button');
      first?.focus();
    });
  }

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

  onFocusOut(event: FocusEvent): void {
    const next = event.relatedTarget;
    if (this.open() && next instanceof Node && !this.host.nativeElement.contains(next)) {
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
