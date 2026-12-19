import { ChangeDetectionStrategy, Component, DestroyRef, inject, input, signal } from '@angular/core';
import { LucideRefreshCw } from '@lucide/angular';
import { age, DeliveryStore, focusNext, nextAction, type Detail, type Preview, type Results } from './delivery.store';
import { Api, Failure } from '../../core/api';
import { SessionStore } from '../../core/session.store';
import { time } from '../../shared/time';

@Component({
  selector: 'mb-delivery',
  providers: [DeliveryStore],
  imports: [LucideRefreshCw],
  host: { '(window:focus)': 'refresh()', '(document:visibilitychange)': 'refresh()' },
  templateUrl: './delivery.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Delivery {
  readonly exceptions = input(false);
  readonly initial = input('');
  readonly store = inject(DeliveryStore);
  readonly session = inject(SessionStore);
  readonly api = inject(Api);
  readonly time = time;
  readonly focusNext = focusNext;
  readonly age = age;
  readonly nextAction = nextAction;
  readonly statuses = ['Pending', 'Submitting', 'Accepted', 'Sent', 'Delivered', 'Read', 'Rejected', 'Failed',
    'Suppressed', 'Expired', 'Unknown', 'Simulated', 'Unverified'];
  readonly stale = signal(false);

  statusTone(state: string): 'good' | 'bad' | 'warn' | '' {
    if (state === 'Delivered' || state === 'Read') return 'good';
    if (state === 'Failed' || state === 'Rejected') return 'bad';
    if (state === 'Unknown' || state === 'Unverified' || state === 'Expired') return 'warn';
    return '';
  }
  readonly destroy = inject(DestroyRef);
  private serial = 0;
  private refreshing = false;
  private filters = new URLSearchParams();
  page = 0;
  private cursors = [''];

  constructor() {
    queueMicrotask(() => {
      if (!this.destroy.destroyed) this.load(this.initial());
    });
    const timer = setInterval(this.refresh.bind(this), 45000);
    this.destroy.onDestroy(() => clearInterval(timer));
  }

  refresh(): void {
    if (this.store.preview() || document.hidden || this.session.pending()) this.stale.set(true);
    else if (!this.refreshing) this.load(this.store.detail()?.id, true);
  }

  load(id = '', background = false): void {
    const work = () => this.fetchResults(id, background);
    if (background) {
      this.refreshing = true;
      void work().catch(error => this.session.report(error)).finally(() => {
        this.refreshing = false;
      });
    } else void this.session.run(work);
  }

  private async fetchResults(id = '', background = false): Promise<void> {
    const serial = ++this.serial;
    const query = new URLSearchParams(this.filters);
    if (this.page) query.set('cursor', this.cursors[this.page]);
    query.set('exceptions', String(this.exceptions()));
    const valid = () => !this.destroy.destroyed && serial === this.serial;
    try {
      if (id) {
        const detail = await this.api.request<Detail>('/v1/deliveries/' + encodeURIComponent(id), 'GET', undefined, background);
        if (valid()) this.store.show(detail);
      } else {
        const results = await this.api.request<Results>('/v1/deliveries?' + query, 'GET', undefined, background);
        if (valid()) this.store.list(results);
      }
      if (valid()) {
        this.stale.set(false);
        if (id && !background) focusNext('delivery-heading');
      }
    } catch (error) {
      if (valid()) {
        this.stale.set(true);
        throw error;
      }
    }
  }

  apply(form: HTMLFormElement): void {
    this.filters = new URLSearchParams();
    for (const [key, value] of new FormData(form)) {
      if (String(value).trim()) this.filters.set(key, String(value).trim());
    }
    this.move(0);
  }

  move(page: number): void {
    if (page > this.page) this.cursors[page] = this.store.results()?.next ?? '';
    this.page = page;
    this.load();
  }

  back(id: string): void {
    this.serial++;
    this.store.show(null);
    if (!this.store.results()) this.load();
    else focusNext('delivery-' + id);
  }

  preview(id: string): void {
    this.serial++;
    void this.session.run(async () => {
      this.store.previewResult(await this.api.request<Preview>('/v1/deliveries/' + id + '/preview', 'POST', {}));
      focusNext('review-reason');
    });
  }

  resume(incidentId: string, reason: string, canaryVerified: boolean): void {
    void this.session.run(async () => {
      await this.api.request('/v1/deliveries/resume', 'POST', { incidentId, reason, canaryVerified });
      if (this.destroy.destroyed) return;
      await this.fetchResults();
      this.session.setNotice('Sender resumed. No blocked message was resent.');
    });
  }

  review(id: string, previewId: string, reason: string, acknowledge = false, repair = false): void {
    void this.session.run(async () => {
      const endpoint = '/v1/deliveries/' + id;
      try {
        if (acknowledge) await this.api.request(endpoint + '/resend', 'POST', { previewId, reason, acknowledge });
        else await this.api.request(endpoint + (repair ? '/repair' : '/review'), 'POST', { previewId, reason });
      } catch (error) {
        if (error instanceof Failure && error.status === 409) this.store.previewResult(null);
        throw error;
      }
      this.store.previewResult(null);
      this.store.show(await this.api.request<Detail>('/v1/deliveries/' + id));
      this.session.setNotice(acknowledge ? 'Linked request authorized. Check its status.' :
        repair ? 'Status rebuilt. No message was sent.' : 'Review recorded. No message was sent.');
    });
  }
}
