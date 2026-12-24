import { NgTemplateOutlet } from '@angular/common';
import { BrnButton } from '@spartan-ng/brain/button';
import { fromEvent } from 'rxjs';
import { toSignal } from '@angular/core/rxjs-interop';
import { TestSend } from './features/templates/test-send';
import {
  afterRenderEffect,
  ChangeDetectionStrategy,
  Component,
  computed,
  inject,
  viewChild,
  type ElementRef,
} from '@angular/core';
import {
  LucideChevronDown, LucideMenu, LucideSend,
  LucideActivity,
  LucideBoxes,
  LucideFileText,
  LucideIndianRupee,
  LucideLayoutDashboard,
  LucideLogOut,
  LucideShieldAlert,
  LucideUser,
  LucideUsers,
  LucideWallet,
} from '@lucide/angular';
import { SankravThemeService } from './core/sankrav-theme.service';
import { takeHandoff } from './core/invitation';
import { SectionHistory, workspaceNavigation } from './core/section-history';
import { canTest, navigation, sectionFromLocation } from './core/access';
import { Team } from './features/team/team';
import { MetaRatesPage } from './features/operations/meta-rates';
import { Summaries } from './features/operations/summaries';
import { clearAttempt, portalPage } from './core/identity-navigation';
import { SessionFacade } from './core/session.facade';
import { SignIn } from './features/sign-in/sign-in';
import { Templates } from './features/templates/templates';
import { Operations } from './features/operations/operations';
import { Delivery } from './features/delivery/delivery';
import { Dialog } from './shared/dialog';
import { SankravThemeToggle } from './shared/sankrav-theme-toggle';
import { measureTopbarOffset, observeStickyOffset } from './shared/sticky-offset';

interface TemplatesRef {
  wizard(): unknown;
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

@Component({
  selector: 'mb-root',
  imports: [
    NgTemplateOutlet, BrnButton, TestSend, LucideMenu, LucideSend, LucideChevronDown,
    SignIn,
    Team,
    Summaries,
    MetaRatesPage,
    LucideUsers,
    Templates,
    Delivery,
    Operations,
    SankravThemeToggle,
    LucideLayoutDashboard,
    LucideBoxes,
    LucideFileText,
    LucideActivity,
    LucideWallet,
    LucideIndianRupee,
    LucideShieldAlert,
    LucideLogOut,
    LucideUser,
  ],
  templateUrl: './app.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: {
    '(window:pagehide)': 'forgetInvitation(); state.reset()',
    '(window:pageshow)': '$event.persisted && session.start()',
    '(window:beforeunload)': 'state.dirty() ? $event.preventDefault() : undefined',
    '(window:hashchange)': 'session.receiveInvitation()',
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
  readonly people = viewChild<{ reload(): void }>('peopleView');
  readonly summaries = viewChild<{ reload(): void }>('summaryView');
  readonly rates = viewChild<{ reload(): void }>('ratesView');
  readonly operations = viewChild<OperationsRef>('operationsView');
  readonly delivery = viewChild<DeliveryRef>('deliveryView');

  readonly choices = computed(() => navigation(this.state.account()));
  private readonly handset = matchMedia('(max-width: 960px)');
  readonly compact = toSignal(fromEvent<Pick<MediaQueryListEvent, 'matches'>>(this.handset, 'change'), { initialValue: this.handset });
  readonly canTest = canTest;
  readonly testSend = viewChild<{ reload(): void }>('testView');
  readonly location = location;
  readonly permitted = computed(() => {
    if (this.state.denied()) return false;
    if (this.section() === 'test-send') return canTest(this.state.account());
    if (this.section() === 'history') return this.state.can('Delivery');
    return this.choices().some(([key]) => key === this.section());
  });

  private readonly navigation = workspaceNavigation(this.state.account, this.state.generation);
  readonly section = this.navigation.section;
  readonly initial = this.navigation.initial;
  readonly exceptionApp = this.navigation.exceptionApp;
  readonly deliveryOpen = this.navigation.deliveryOpen;
  readonly sectionTitle = computed(() => {
    const active = this.section();
    if (active === 'history') return 'Delivery history';
    for (const [key, label] of this.choices()) {
      if (key === active) return label;
    }
    return 'Workspace';
  });
  private readonly history = new SectionHistory();

  skipToMain(event: Event): void {
    event.preventDefault();
    const main = this.mainRegion()?.nativeElement;
    if (!main) return;
    const offset = measureTopbarOffset(this.topbar()?.nativeElement);
    const top = Math.max(0, main.getBoundingClientRect().top + window.scrollY - offset);
    window.scrollTo({ top, behavior: 'auto' });
    main.focus({ preventScroll: true });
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
      if (!push) this.history.restore(poppedIdx);
    };
    if (this.state.pending() || this.state.unavailable()) {
      restoreHistory();
      return;
    }
    if (!this.state.denied() && this.section() === section && (section !== 'exceptions' || this.exceptionApp() === id)) return;
    const change = () => {
      this.state.clear();
      this.state.dirtyState(false);
      this.deliveryOpen.set(false);
      this.exceptionApp.set(section === 'exceptions' ? id : '');
      this.initial.set(section === 'history' || section === 'test-send' ? id : '');
      this.section.set(section);
      this.history.visit(section, push, poppedIdx);
      requestAnimationFrame(() => this.mainRegion()?.nativeElement.focus());
    };
    const editor = this.templates()?.editor();
    if (editor) void editor.leave(change, restoreHistory);
    else change();
  }

  readonly forgetInvitation = takeHandoff;

  syncFromUrl(): void {
    const next = sectionFromLocation();
    if (this.state.account()) {
      this.history.pop(next, this.section(), (section, popped) => this.navigate(section, '', false, popped));
    } else {
      if (next !== 'join') {
        this.forgetInvitation();
        clearAttempt();
        if (this.section() === 'join') this.session.start();
      }
      this.section.set(next);
    }
  }

  constructor() {
    afterRenderEffect(onCleanup => onCleanup(observeStickyOffset(this.topbar()?.nativeElement)));
    afterRenderEffect(() => {
      const dialog = this.modal()?.nativeElement;
      if (dialog && !dialog.open) dialog.showModal();
      if (this.state.error()) this.alert()?.nativeElement.focus();
    });
    this.session.start();
  }

  focus(field: string): void {
    const target = document.getElementById(field);
    const control = target?.querySelector<HTMLElement>('input, select, textarea') ?? target ?? document.getElementById('body');
    const editor = this.templates()?.editor();
    if (editor && control) editor.steps.reveal(control);
    else control?.focus();
  }

  switchHistory(delivery: boolean): void {
    if (this.state.pending() || this.state.unavailable() || delivery === this.deliveryOpen()) return;
    this.state.clear();
    this.deliveryOpen.set(delivery);
  }

  reload(): void {
    const page = this.templates();
    const view = this.testSend() ?? this.people() ?? this.summaries() ?? this.rates();
    if (view) view.reload();
    else if (this.delivery()) this.delivery()?.load(this.delivery()?.store.detail()?.id);
    else if (this.operations()) void this.operations()?.load();
    else if (page) page.reload();
    else this.session.start();
  }
}
