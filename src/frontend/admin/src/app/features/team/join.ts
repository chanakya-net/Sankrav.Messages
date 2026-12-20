import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core';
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
  readonly state = this.session.state;
  readonly invitation = signal(takeInvitation() ?? (this.state.resumeInvitation() ? 'resume' : ''));
  readonly legacy = computed(() => this.invitation() !== 'resume' && !this.invitation().endsWith('.mail'));
  readonly submitted = signal(false);

  accept(code?: HTMLInputElement): void {
    if (this.state.pending() || this.state.account() || !this.invitation()) return;
    if (this.legacy() && !code?.reportValidity()) return;
    const credential = this.invitation() + (code ? '.' + code.value.trim().toUpperCase() : '');
    if (code) code.value = '';
    this.submitted.set(true);
    this.forget();
    this.session.signIn(true, credential);
  }

  forget(): void {
    this.invitation.set('');
  }
}
