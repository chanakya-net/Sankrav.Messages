import {
  afterRenderEffect,
  ChangeDetectionStrategy,
  Component,
  inject,
  signal,
  viewChild,
  type ElementRef,
} from '@angular/core';
import {
  LucideActivity,
  LucideBoxes,
  LucideFileText,
  LucideLayoutDashboard,
  LucideLogOut,
  LucideShieldAlert,
  LucideUser,
  LucideWallet,
} from '@lucide/angular';
import { SankravThemeService } from './core/sankrav-theme.service';
import { portalPage } from './core/identity-navigation';
import { SessionFacade } from './core/session.facade';
import { SignIn } from './features/sign-in/sign-in';
import { Templates } from './features/templates/templates';
import { Operations } from './features/operations/operations';
import { Delivery } from './features/delivery/delivery';
import { Dialog } from './shared/dialog';
import { SankravThemeToggle } from './shared/sankrav-theme-toggle';

const SECTIONS = new Set(['overview', 'applications', 'templates', 'usage', 'budgets', 'exceptions']);

function sectionFromLocation(): string {
  const segment = location.pathname.replace(/^\/+|\/+$/g, '').split('/')[0] ?? '';
  return SECTIONS.has(segment) ? segment : 'templates';
}

@Component({
  selector: 'mb-root',
  imports: [
    SignIn,
    Templates,
    Delivery,
    Operations,
    SankravThemeToggle,
    LucideLayoutDashboard,
    LucideBoxes,
    LucideFileText,
    LucideActivity,
    LucideWallet,
    LucideShieldAlert,
    LucideLogOut,
    LucideUser,
  ],
  templateUrl: './app.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: {
    '(window:pagehide)': 'state.reset()',
    '(window:pageshow)': 'restore($event)',
    '(window:beforeunload)': 'beforeUnload($event)',
    '(window:popstate)': 'syncFromUrl()',
  },
})
export class App {
  readonly theme = inject(SankravThemeService);
  readonly portalPage = portalPage;
  readonly session = inject(SessionFacade);
  readonly state = this.session.state;
  readonly dialog = inject(Dialog);
  readonly modal = viewChild<ElementRef<HTMLDialogElement>>('modal');
  readonly alert = viewChild<ElementRef<HTMLElement>>('alert');
  readonly templates = viewChild(Templates);
  readonly operations = viewChild(Operations);
  readonly delivery = viewChild(Delivery);

  readonly choices: readonly (readonly [string, string])[] = [
    ['overview', 'Overview'],
    ['applications', 'Applications'],
    ['templates', 'Templates'],
    ['usage', 'Usage and history'],
    ['budgets', 'Budgets and reconciliation'],
    ['exceptions', 'Exceptions and audit'],
  ];

  readonly section = signal(sectionFromLocation());
  readonly initial = signal('');
  private wasSignedIn = false;

  timeline(event: Event): void {
    if (event instanceof CustomEvent && typeof event.detail === 'string') this.navigate('history', event.detail);
  }

  navigate(section: string, id = '', push = true): void {
    if (this.state.pending() || this.state.unavailable() || this.section() === section) return;
    const change = () => {
      this.state.clear();
      this.state.dirtyState(false);
      this.initial.set(id);
      this.section.set(section);
      if (push && SECTIONS.has(section)) {
        const target = '/' + section;
        if (location.pathname !== target) history.pushState(null, '', target);
      }
    };
    const editor = this.templates()?.editor();
    if (editor) void editor.leave(change);
    else change();
  }

  syncFromUrl(): void {
    if (!this.state.account()) return;
    const next = sectionFromLocation();
    if (next !== this.section()) this.navigate(next, '', false);
  }

  constructor() {
    afterRenderEffect(() => {
      const signedIn = !!this.state.account();
      if (signedIn !== this.wasSignedIn) {
        this.section.set(sectionFromLocation());
        this.initial.set('');
      }
      this.wasSignedIn = signedIn;
    });
    afterRenderEffect(() => this.modal()?.nativeElement.showModal());
    afterRenderEffect(() => {
      if (this.state.error()) this.alert()?.nativeElement.focus();
    });
    this.session.start();
  }

  restore(event: Event): void {
    if (event instanceof PageTransitionEvent && event.persisted) this.session.start();
  }

  beforeUnload(event: Event): void {
    if (this.state.dirty()) event.preventDefault();
  }

  focus(field: string): void {
    const target = document.getElementById(field);
    const control = target?.querySelector<HTMLElement>('input, select, textarea') ?? target ?? document.getElementById('body');
    const editor = this.templates()?.editor();
    if (editor && control) editor.steps.reveal(control);
    else control?.focus();
  }

  reload(): void {
    const page = this.templates();
    if (this.operations()) void this.operations()?.load();
    else if (this.delivery()) this.delivery()?.load(this.delivery()?.store.detail()?.id);
    else if (page) page.reload();
    else this.session.start();
  }
}
