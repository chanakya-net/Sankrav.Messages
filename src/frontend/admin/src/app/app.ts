import { afterRenderEffect, ChangeDetectionStrategy, Component, inject, viewChild, type ElementRef } from '@angular/core';
import { SessionFacade } from './core/session.facade';
import { SignIn } from './features/sign-in/sign-in';
import { Templates } from './features/templates/templates';
import { Dialog } from './shared/dialog';

@Component({
  selector: 'mb-root',
  imports: [SignIn, Templates],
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

  constructor() {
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
    if (page) page.reload();
    else this.session.start();
  }
}
