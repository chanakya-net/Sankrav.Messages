import {
  afterRenderEffect, ChangeDetectionStrategy, Component, DestroyRef, type ElementRef, inject, signal, viewChild,
} from '@angular/core';
import { mailpitLink } from '../../core/identity-navigation';
import { Api } from '../../core/api';
import { PagedQuery } from '../../shared/paged-query';
import { time } from '../../shared/time';
import {
  actions, type Action, invalidAlias, invalidEmail, invalidReason, type Item, mailStatus, teamPath, type TeamPage, type TeamResult,
} from './team-action';

@Component({
  selector: 'mb-team',
  templateUrl: './team.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Team {
  readonly list = new PagedQuery<TeamPage>(() => '/v1/team');
  readonly session = this.list.session;
  private readonly api = inject(Api);
  private readonly destroy = inject(DestroyRef);
  readonly states = ['Active', 'Disabled', 'Setting up', 'Unavailable', 'Open', 'Replaced', 'Expired', 'Accepted', 'Revoked'];
  readonly time = time;
  readonly actions = actions;
  readonly prompt = signal<{ action: Action; target?: Item } | null>(null);
  readonly email = viewChild<ElementRef<HTMLInputElement>>('email');
  readonly mailStatus = mailStatus;
  readonly mailpitLink = mailpitLink;
  readonly feedback = signal('');
  readonly modal = viewChild<ElementRef<HTMLDialogElement>>('modal');

  constructor() {
    this.reload();
    afterRenderEffect(() => {
      if (this.session.unavailable()) {
        this.close();
        return;
      }
      const dialog = this.modal()?.nativeElement;
      if (dialog && !dialog.open) dialog.showModal();
    });
  }

  reload(): void {
    this.list.reload();
  }

  open(action: Action, target?: Item): void {
    this.feedback.set('');
    this.prompt.set({ action, target });
  }

  close(): void {
    this.modal()?.nativeElement.close();
    this.prompt.set(null);
    this.feedback.set('');
  }

  private validate(alias: HTMLInputElement, reason: HTMLInputElement, email?: HTMLInputElement): boolean {
    const aliasError = alias.readOnly ? '' : invalidAlias(alias.value);
    const emailError = email ? invalidEmail(email, !!mailpitLink(this.list.data()?.localInbox)) : '';
    const error = aliasError || emailError || invalidReason(reason.value);
    if (!error) return true;
    this.feedback.set(error);
    (aliasError ? alias : emailError ? email : reason)?.focus();
    return false;
  }

  async confirm(alias: HTMLInputElement, reason: HTMLInputElement): Promise<void> {
    const request = this.prompt();
    if (!request || this.session.pending()) return;
    const { action, target } = request;
    const email = this.email()?.nativeElement;
    if ((action === 'invite' || action === 'replace') && !email) return;
    if (!this.validate(alias, reason, email)) return;
    const body = {
      reason: reason.value.trim(),
      ...(target ? { version: target.version } : { alias: alias.value }),
      ...(email ? { email: email.value.trim() } : {}),
    };
    const epoch = this.session.epoch();
    this.close();
    let notice = 'Access changes saved.';
    await this.session.run(async () => {
      const result = await this.api.request<TeamResult>(teamPath(action, target), 'POST', body);
      if (action === 'invite' || action === 'replace') {
        const title = action === 'invite' ? 'Invitation created' : 'Invitation replaced';
        notice = [title, mailStatus(result.delivery) || 'Email status unavailable', result.maskedEmail,
          'Expires ' + time(result.expires)].filter(Boolean).join(' · ');
      }
    });
    if (!this.session.active(epoch, !this.destroy.destroyed) || this.session.error()) return;
    this.reload();
    this.session.setNotice(notice);
  }
}
