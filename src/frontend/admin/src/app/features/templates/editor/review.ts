import { ChangeDetectionStrategy, Component, computed, effect, inject, input, output, signal } from '@angular/core';
import { Dialog } from '../../../shared/dialog';
import { time } from '../../../shared/time';
import { title } from '../draft';
import type { Detail, Operation } from '../models';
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
  readonly time = time;
  readonly now = signal(Date.now());
  readonly busy = computed(() => ['Queued', 'Running', 'RateLimited', 'Uncertain'].includes(this.detail().operation?.state ?? ''));
  readonly stale = computed(() => {
    const observed = this.detail().revision.observed;
    return !!observed && this.now() - Date.parse(observed) >= (this.session.account()?.freshMinutes ?? 0) * 60000;
  });
  readonly wait = computed(() => Date.parse(this.detail().revision.nextSync ?? '') - this.now());

  constructor() {
    effect(cleanup => {
      const { revision, operation } = this.detail();
      const delay = Date.parse(revision.nextSync ?? '') - Date.now();
      if (delay > 0) {
        const timer = setTimeout(() => this.now.set(Date.now()), delay + 200);
        cleanup(() => clearTimeout(timer));
      }
      if (!operation || !this.busy() || operation.state === 'Uncertain' || revision.stop) return;
      const due = Date.parse(operation.due) - Date.now();
      const interval = operation.state === 'RateLimited' && due > 0 ? Math.min(3600000, Math.max(4500, due)) : 4500;
      const poll = setTimeout(() => this.poll(operation), interval);
      cleanup(() => clearTimeout(poll));
    });
  }

  private poll(operation: Operation): void {
    if (this.session.pending() || this.session.dirty()) return;
    void this.session.run(async () => {
      await this.catalog.api.request('/v1/template-operations/' + operation.id, 'GET', undefined, true);
      await this.catalog.load(this.detail().revision.id, true);
    });
  }

  async change(action: 'submit' | 'sync'): Promise<void> {
    const r = this.detail().revision;
    if (action === 'submit') {
      const target = this.session.account()?.simulation ? 'local simulation' : 'Meta test account';
      const fields = [...r.draft.headerFields, ...r.draft.bodyFields].map(field => field.name + ' = ' + field.example);
      const description = [title(r), r.providerName, target, r.sampleType || 'No media', fields.join(', ')].join(' · ');
      const message = description + '. This freezes the saved version and its synthetic examples.';
      if (!await this.dialog.ask('Submit for review?', message, ['Cancel', 'Submit'])) return;
    }
    await this.session.run(async () => {
      await this.catalog.api.request(base(r.id) + '/' + action, 'POST', { version: r.version });
      await this.catalog.load(r.id);
    });
  }
}
