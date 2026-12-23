import {
  ChangeDetectionStrategy, Component, computed, DestroyRef, effect, inject, input, linkedSignal, output, signal,
} from '@angular/core';
import { Failure } from '../../../core/api';
import { Dialog } from '../../../shared/dialog';
import { time } from '../../../shared/time';
import { title } from '../draft';
import { otpAction, type Detail, type Operation } from '../models';
import { base, CatalogFacade } from '../store/catalog.facade';

@Component({
  selector: 'mb-review',
  templateUrl: './review.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Review {
  readonly detail = input.required<Detail>();
  readonly duplicate = output<void>();
  readonly catalog = inject(CatalogFacade);
  readonly session = this.catalog.session;
  private readonly dialog = inject(Dialog);
  private readonly destroy = inject(DestroyRef);
  readonly time = time;
  readonly now = signal(Date.now());
  readonly operation = linkedSignal(() => this.detail().operation);
  readonly refreshRequired = linkedSignal(() => {
    this.detail();
    return false;
  });
  readonly busy = computed(() => ['Queued', 'Running', 'RateLimited', 'Uncertain'].includes(this.operation()?.state ?? ''));
  readonly stale = computed(() => {
    const observed = this.detail().revision.observed;
    return !!observed && this.now() - Date.parse(observed) >= (this.session.account()?.freshMinutes ?? 0) * 60000;
  });
  readonly wait = computed(() => Date.parse(this.detail().revision.nextSync ?? '') - this.now());

  constructor() {
    effect(cleanup => {
      const { revision } = this.detail();
      const operation = this.operation();
      const delay = Date.parse(revision.nextSync ?? '') - Date.now();
      if (delay > 0) {
        const timer = setTimeout(() => this.now.set(Date.now()), delay + 200);
        cleanup(() => clearTimeout(timer));
      }
      if (!operation || !this.busy() || operation.state === 'Uncertain' || revision.stop) return;
      const due = Date.parse(operation.due) - Date.now();
      const interval = operation.state === 'RateLimited' && due > 0 ? Math.min(3600000, Math.max(4500, due)) : 4500;
      const poll = setTimeout(() => void this.poll(operation), interval);
      cleanup(() => clearTimeout(poll));
    });
  }

  private async poll(operation: Operation): Promise<void> {
    if (this.session.pending() || this.session.dirty() || this.session.unavailable() || document.hidden) {
      this.refreshRequired.set(true);
      return;
    }
    const revision = this.detail().revision.id;
    const epoch = this.session.epoch();
    try {
      const current = await this.catalog.api.request<Operation>('/v1/template-operations/' + operation.id, 'GET', undefined, true);
      if (this.session.active(epoch, !this.destroy.destroyed) && revision === this.detail().revision.id
        && operation.id === this.operation()?.id) {
        this.operation.set(current);
        this.refreshRequired.set(true);
      }
    } catch (error) {
      if (!this.session.active(epoch, !this.destroy.destroyed) || revision !== this.detail().revision.id) return;
      this.refreshRequired.set(true);
      if (error instanceof Failure && (error.unavailable || [401, 403].includes(error.status))) await this.session.report(error);
    }
  }

  refreshReview(): void {
    void this.session.run(() => this.catalog.load(this.detail().revision.id));
  }

  async change(action: 'submit' | 'sync'): Promise<void> {
    const r = this.detail().revision;
    const epoch = this.session.epoch();
    if (action === 'submit') {
      const target = this.session.account()?.simulation ? 'local simulation' : 'Meta · ' + this.session.label();
      const fields = [...r.draft.headerFields, ...r.draft.bodyFields].map(field => field.name + ' = ' + field.example);
      const buttons = r.draft.buttons.map(button => button.example).filter(Boolean);
      const otp = r.draft.authentication;
      if (otp?.libraryTemplateName) fields.push(otp.libraryTemplateName, otp.fixedPurpose ?? '');
      if (otp) buttons.push(otpAction(otp), 'Delivery timeout ' + (otp.deliverySeconds ?? 600) + ' seconds');
      const description = [title(r), 'Edit ' + r.version, r.providerName, target, r.sampleType || 'No media',
        ...fields, ...buttons].filter(Boolean).join(' · ');
      const message = description + '. This freezes the saved version and its synthetic examples. ' + (this.detail().advice ?? '');
      if (!await this.dialog.ask('Submit for review?', message, ['Cancel', 'Submit'], this.destroy)) return;
    }
    if (!this.session.active(epoch, !this.destroy.destroyed)) return;
    await this.session.run(async () => {
      await this.catalog.api.request(base(r.id) + '/' + action, 'POST', { version: r.version });
      if (this.session.active(epoch, !this.destroy.destroyed)) await this.catalog.load(r.id);
    });
  }
}
