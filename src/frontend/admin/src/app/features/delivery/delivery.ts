import { NgTemplateOutlet } from '@angular/common';
import { afterRenderEffect, viewChild, type ElementRef, type TemplateRef,
  ChangeDetectionStrategy, Component, DestroyRef, inject, input, signal, type OnInit } from '@angular/core';
import { LucideSlidersHorizontal, LucideRefreshCw, LucideX, LucideHistory, LucideInfo } from '@lucide/angular';
import { age, DeliveryStore, focusNext, nextAction, type Detail, type Preview, type Results } from './delivery.store';
import { Api, Failure } from '../../core/api';
import { SessionStore } from '../../core/session.store';
import { blockReason } from '../../shared/block-reason';
import { time } from '../../shared/time';

@Component({
  selector: 'mb-delivery',
  providers: [DeliveryStore],
  imports: [LucideSlidersHorizontal, NgTemplateOutlet, LucideRefreshCw, LucideX, LucideHistory, LucideInfo],
  host: { '(window:focus)': 'refresh()', '(document:visibilitychange)': 'refresh()' },
  templateUrl: './delivery.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Delivery implements OnInit {
  readonly feedback = input<TemplateRef<unknown>>();
  private readonly modal = viewChild<ElementRef<HTMLDialogElement>>('timeline');
  readonly embedded = input(false);
  readonly appliedExtras = signal(0);
  private focusResults = false;
  readonly moreFilters = signal(false);
  readonly exceptions = input(false);
  readonly initial = input('');
  readonly application = input('');
  readonly store = inject(DeliveryStore);
  readonly session = inject(SessionStore);
  readonly api = inject(Api);
  readonly blockReason = blockReason;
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
    afterRenderEffect(() => {
      const dialog = this.modal()?.nativeElement;
      if (this.session.pending() || this.session.unavailable()) return;
      if (this.focusResults) {
        this.focusResults = false;
        document.getElementById('delivery-results')?.focus();
      }
      if (dialog && !dialog.open) dialog.showModal();
      if (dialog && (!dialog.contains(document.activeElement) || document.activeElement === dialog ||
        document.activeElement === dialog.querySelector('header button'))) {
        dialog.querySelector<HTMLElement>('#delivery-heading')?.focus({ preventScroll: true });
      }
    });
    const timer = setInterval(this.refresh.bind(this), 45000);
    this.destroy.onDestroy(() => {
      this.serial++;
      clearInterval(timer);
    });
  }

  ngOnInit(): void {
    const app = this.application().trim();
    if (app) this.filters.set('application', app);
    if (!this.destroy.destroyed) this.load(this.initial());
  }

  refresh(): void {
    if (this.store.detail() || this.store.preview() || document.hidden || this.session.pending() || this.session.unavailable()) {
      this.stale.set(true);
    }
    else if (!this.refreshing) this.load(undefined, true);
  }

  load(id = '', background = false): void {
    if (background) {
      const epoch = this.session.epoch();
      this.refreshing = true;
      void this.fetchResults(id, true).catch(async error => {
        if (this.session.active(epoch, !this.destroy.destroyed)) await this.session.report(error);
      }).finally(() => {
        this.refreshing = false;
      });
    } else void this.session.run(this.fetchResults.bind(this, id, false));
  }

  private async fetchResults(id = '', background = false): Promise<void> {
    const serial = ++this.serial;
    const epoch = this.session.epoch();
    const query = new URLSearchParams(this.filters);
    if (this.page) query.set('cursor', this.cursors[this.page]);
    query.set('exceptions', String(this.exceptions()));
    const valid = () => this.session.active(epoch, !this.destroy.destroyed && serial === this.serial);
    try {
      if (id) {
        const detail = await this.api.request<Detail>('/v1/deliveries/' + encodeURIComponent(id), 'GET', undefined, background);
        if (valid()) this.store.show(detail);
      } else {
        const results = await this.api.request<Results>('/v1/deliveries?' + query, 'GET', undefined, background);
        if (valid()) this.store.list(results);
      }
      if (valid()) this.stale.set(false);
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
    let extras = 0;
    for (const name of ['merchant', 'template', 'date', 'conflict']) {
      if (this.filters.has(name)) extras++;
    }
    this.appliedExtras.set(extras);
    this.move(0);
  }

  move(page: number): void {
    if (page > this.page) this.cursors[page] = this.store.results()?.next ?? '';
    this.page = page;
    this.load();
  }

  back(id: string): void {
    if (this.session.pending()) return;
    this.serial++;
    this.modal()?.nativeElement.close();
    this.store.show(null);
    if (!this.store.results()) {
      this.focusResults = true;
      this.load();
    }
    else focusNext('delivery-' + id);
  }

  preview(id: string): void {
    const serial = ++this.serial;
    const epoch = this.session.epoch();
    void this.session.run(async () => {
      const result = await this.api.request<Preview>('/v1/deliveries/' + id + '/preview', 'POST', {});
      if (!this.session.active(epoch, !this.destroy.destroyed && serial === this.serial)) return;
      this.store.previewResult(result);
      focusNext('review-reason');
    });
  }

  resume(incidentId: string, reason: string, canaryVerified: boolean): void {
    const serial = this.serial;
    const epoch = this.session.epoch();
    void this.session.run(async () => {
      await this.api.request('/v1/deliveries/resume', 'POST', { incidentId, reason, canaryVerified });
      if (!this.session.active(epoch, !this.destroy.destroyed && serial === this.serial)) return;
      await this.fetchResults();
      if (this.session.active(epoch, !this.destroy.destroyed)) {
        this.session.setNotice('Sender resumed. No blocked message was resent.');
      }
    });
  }

  review(id: string, previewId: string, reason: string, acknowledge = false, repair = false): void {
    const serial = this.serial;
    const epoch = this.session.epoch();
    void this.session.run(async () => {
      const endpoint = '/v1/deliveries/' + id;
      try {
        if (acknowledge) await this.api.request(endpoint + '/resend', 'POST', { previewId, reason, acknowledge });
        else await this.api.request(endpoint + (repair ? '/repair' : '/review'), 'POST', { previewId, reason });
      } catch (error) {
        if (this.session.active(epoch, !this.destroy.destroyed && serial === this.serial)
          && error instanceof Failure && error.status === 409) this.store.previewResult(null);
        throw error;
      }
      if (!this.session.active(epoch, !this.destroy.destroyed && serial === this.serial)) return;
      this.store.previewResult(null);
      const detail = await this.api.request<Detail>('/v1/deliveries/' + id);
      if (!this.session.active(epoch, !this.destroy.destroyed && serial === this.serial)) return;
      this.store.show(detail);
      this.session.setNotice(acknowledge ? 'Linked request authorized. Check its status.' :
        repair ? 'Status rebuilt. No message was sent.' : 'Review recorded. No message was sent.');
    });
  }

}
