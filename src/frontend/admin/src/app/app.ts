import { afterRenderEffect, ChangeDetectionStrategy, Component, inject, signal, viewChild, type ElementRef } from '@angular/core';
import { SessionFacade } from './core/session.facade';
import { SignIn } from './features/sign-in/sign-in';
import { Templates } from './features/templates/templates';
import { Operations } from './features/operations/operations';
import { Delivery } from './features/delivery/delivery';
import { Dialog } from './shared/dialog';

@Component({
  selector: 'mb-root',
  imports: [SignIn, Templates, Delivery, Operations],
  templateUrl: './app.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: {
    '(window:pagehide)': 'state.reset()',
    '(window:pageshow)': 'restore($event)',
    '(window:beforeunload)': 'beforeUnload($event)',
  },
})
export class App {
  readonly session = inject(SessionFacade);
  readonly state = this.session.state;
  readonly dialog = inject(Dialog);
  readonly modal = viewChild<ElementRef<HTMLDialogElement>>('modal');
  readonly alert = viewChild<ElementRef<HTMLElement>>('alert');
  readonly templates = viewChild(Templates);

  readonly operations = viewChild(Operations);
  readonly choices = [
    ['overview', 'Overview'], ['applications', 'Applications'], ['templates', 'Templates'],
    ['usage', 'Usage and history'], ['budgets', 'Budgets and reconciliation'], ['exceptions', 'Exceptions and audit'],
  ];
  readonly delivery = viewChild(Delivery);
  readonly section = signal('templates');
  readonly initial = signal('');

  timeline(event: Event): void {
    if (event instanceof CustomEvent && typeof event.detail === 'string') this.navigate('history', event.detail);
  }

  navigate(section: string, id = ''): void {
    if (this.state.pending() || this.section() === section) return;
    const change = () => {
      this.state.clear();
      this.state.dirtyState(false);
      this.initial.set(id);
      this.section.set(section);
    };
    const editor = this.templates()?.editor();
    if (editor) void editor.leave(change);
    else change();
  }

  constructor() {
    afterRenderEffect(() => {
      if (!this.state.account()) {
        this.section.set('templates');
        this.initial.set('');
      }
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
    (target?.querySelector<HTMLElement>('input, select, textarea') ?? target ?? document.getElementById('body'))?.focus();
  }

  reload(): void {
    const page = this.templates();
    if (this.operations()) void this.operations()?.load();
    else if (this.delivery()) this.delivery()?.load(this.delivery()?.store.detail()?.id);
    else if (page) page.reload();
    else this.session.start();
  }
}
