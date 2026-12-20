import {
  afterRenderEffect, ChangeDetectionStrategy, Component, DestroyRef, type ElementRef, inject, signal, viewChild,
} from '@angular/core';
import { Api } from '../../core/api';
import { PagedQuery } from '../../shared/paged-query';
import { time } from '../../shared/time';
import { actions, type Action, type Delivery, invalidAlias, invalidReason, type Item, teamPath, type TeamPage } from './team-action';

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
  readonly delivery = signal<Delivery | null>(null);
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
    const issued = this.delivery();
    this.delivery.set(null);
    this.prompt.set(null);
    this.feedback.set('');
    if (issued && !this.session.unavailable()) this.list.reload();
  }

  async copy(value: string, name: string): Promise<void> {
    const current = this.delivery();
    let result = name + ' copied.';
    try {
      await navigator.clipboard.writeText(value);
    } catch {
      result = 'Copy failed. Select the ' + name.toLowerCase() + ' and copy it manually, or replace this invitation.';
    }
    if (current === this.delivery()) this.feedback.set(result);
  }

  async confirm(alias: HTMLInputElement, reason: HTMLInputElement): Promise<void> {
    const request = this.prompt();
    if (!request || this.session.pending()) return;
    const { action, target } = request;
    const aliasError = target ? '' : invalidAlias(alias.value);
    const error = aliasError || invalidReason(reason.value);
    if (error) {
      this.feedback.set(error);
      (aliasError ? alias : reason).focus();
      return;
    }
    const body = { reason: reason.value.trim(), ...(target ? { version: target.version } : { alias: alias.value }) };
    const epoch = this.session.epoch();
    this.close();
    await this.session.run(async () => {
      const result = await this.api.request<Delivery | { state: string }>(teamPath(action, target), 'POST', body);
      if (this.session.active(epoch, !this.destroy.destroyed) && 'link' in result && result.link) this.delivery.set(result);
    });
    if (!this.session.active(epoch, !this.destroy.destroyed) || this.session.error() || this.delivery()) return;
    this.reload();
    this.session.setNotice(action === 'invite' || action === 'replace'
      ? 'Invitation saved. Replace it if you did not receive both credentials.'
      : 'Access changes saved.');
  }
}
