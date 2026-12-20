import {
  afterRenderEffect,
  ChangeDetectionStrategy,
  Component,
  computed,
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
import { measureTopbarOffset, observeStickyOffset } from './shared/sticky-offset';

const SECTIONS = new Set(['overview', 'applications', 'templates', 'usage', 'budgets', 'exceptions']);

interface TemplatesRef {
  editor(): { leave(next: () => void, onStay?: () => void): Promise<void>; steps: { reveal(el: HTMLElement): void } } | undefined;
  reload(): void;
}

interface OperationsRef {
  load(): Promise<void>;
}

interface DeliveryRef {
  load(id?: string): void;
  store: { detail(): { id?: string } | null };
}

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
  readonly topbar = viewChild<ElementRef<HTMLElement>>('topbar');
  readonly mainRegion = viewChild<ElementRef<HTMLElement>>('mainRegion');
  readonly templates = viewChild<TemplatesRef>('templatesView');
  readonly operations = viewChild<OperationsRef>('operationsView');
  readonly delivery = viewChild<DeliveryRef>('deliveryView');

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
  readonly exceptionApp = signal('');
  readonly deliveryOpen = signal(false);
  readonly sectionTitle = computed(() => {
    const active = this.section();
    if (active === 'history') return 'Delivery history';
    for (const [key, label] of this.choices) {
      if (key === active) return label;
    }
    return 'Workspace';
  });
  private wasSignedIn = false;
  private activeIdx = typeof history.state?.mbIdx === 'number' ? history.state.mbIdx : 0;
  private pendingRestore: number | null = null;

  skipToMain(event: Event): void {
    event.preventDefault();
    const main = this.mainRegion()?.nativeElement;
    if (!main) return;
    const offset = measureTopbarOffset(this.topbar()?.nativeElement);
    const top = Math.max(0, main.getBoundingClientRect().top + window.scrollY - offset);
    window.scrollTo({ top, behavior: 'auto' });
    main.focus({ preventScroll: true });
  }

  onDeliveryToggle(event: Event): void {
    this.deliveryOpen.set(event.target instanceof HTMLDetailsElement && event.target.open);
  }

  reloadPage(): void {
    location.reload();
  }

  openFromOperations(target: string): void {
    const [section, app = ''] = target.split(':');
    this.navigate(section, app);
  }

  timeline(event: Event): void {
    if (event instanceof CustomEvent && typeof event.detail === 'string') this.navigate('history', event.detail);
  }

  navigate(section: string, id = '', push = true, poppedIdx?: number | null): void {
    const restoreHistory = () => {
      if (push) return;
      const targetIdx = poppedIdx ?? this.activeIdx - 1;
      const delta = this.activeIdx - targetIdx;
      if (delta !== 0) {
        this.pendingRestore = this.activeIdx;
        history.go(delta);
      }
    };
    if (this.state.pending() || this.state.unavailable()) {
      restoreHistory();
      return;
    }
    if (this.section() === section && (section !== 'exceptions' || this.exceptionApp() === id)) return;
    const change = () => {
      this.pendingRestore = null;
      this.state.clear();
      this.state.dirtyState(false);
      this.deliveryOpen.set(false);
      this.exceptionApp.set(section === 'exceptions' ? id : '');
      this.initial.set(section === 'history' ? id : '');
      this.section.set(section);
      if (push && SECTIONS.has(section)) {
        const target = '/' + section;
        if (location.pathname !== target) {
          this.activeIdx += 1;
          history.pushState({ mbIdx: this.activeIdx }, '', target);
        }
      } else if (!push) {
        if (poppedIdx != null) {
          this.activeIdx = poppedIdx;
        } else {
          this.activeIdx = Math.max(0, this.activeIdx - 1);
          const baseState = history.state && typeof history.state === 'object' ? history.state : {};
          history.replaceState({ ...baseState, mbIdx: this.activeIdx }, '', location.pathname + location.search + location.hash);
        }
      }
      requestAnimationFrame(() => this.mainRegion()?.nativeElement.focus());
    };
    const editor = this.templates()?.editor();
    if (editor) void editor.leave(change, restoreHistory);
    else change();
  }

  syncFromUrl(): void {
    const stateIdx = typeof history.state?.mbIdx === 'number' ? history.state.mbIdx : null;
    if (this.pendingRestore !== null) {
      const restoring = this.pendingRestore;
      this.pendingRestore = null;
      if (stateIdx === restoring) return;
    }
    if (!this.state.account()) return;
    const next = sectionFromLocation();
    if (next !== this.section()) {
      this.navigate(next, '', false, stateIdx);
    } else if (stateIdx !== null) {
      this.activeIdx = stateIdx;
    } else {
      this.activeIdx += 1;
      const baseState = history.state && typeof history.state === 'object' ? history.state : {};
      history.replaceState({ ...baseState, mbIdx: this.activeIdx }, '', location.pathname + location.search + location.hash);
    }
  }

  constructor() {
    if (typeof history.state?.mbIdx !== 'number') {
      const baseState = history.state && typeof history.state === 'object' ? history.state : {};
      history.replaceState({ ...baseState, mbIdx: this.activeIdx }, '', location.pathname + location.search + location.hash);
    }
    afterRenderEffect(() => {
      const signedIn = !!this.state.account();
      if (signedIn !== this.wasSignedIn) {
        this.section.set(sectionFromLocation());
        this.initial.set('');
      }
      this.wasSignedIn = signedIn;
    });
    afterRenderEffect(onCleanup => onCleanup(observeStickyOffset(this.topbar()?.nativeElement)));
    afterRenderEffect(() => {
      const dialog = this.modal()?.nativeElement;
      if (dialog && !dialog.open) dialog.showModal();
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
