import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { takeInvitation } from '../../core/invitation';
import { SessionFacade } from '../../core/session.facade';

@Component({
  selector: 'mb-join',
  templateUrl: './join.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { '(window:pagehide)': 'forget()' },
})
export class Join {
  readonly session = inject(SessionFacade);
  readonly invitation = signal(takeInvitation());
  readonly submitted = signal(false);

  accept(code: HTMLInputElement): void {
    if (this.session.state.pending() || this.session.state.account() || !this.invitation()) return;
    const credential = this.invitation() + '.' + code.value.trim().toUpperCase();
    code.value = '';
    this.submitted.set(true);
    this.forget();
    this.session.signIn(true, credential);
  }

  forget(): void {
    this.invitation.set('');
  }
}
