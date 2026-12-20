import { ChangeDetectionStrategy, Component, computed, DestroyRef, effect, inject, input, output, signal, untracked } from '@angular/core';
import { endWith, NEVER } from 'rxjs';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { RequestCancelled } from '../../core/api';
import { LucideRefreshCw } from '@lucide/angular';
import { SessionStore } from '../../core/session.store';
import { Dialog } from '../../shared/dialog';
import { time } from '../../shared/time';
import { BudgetChart } from './charts/budget-chart';
import {
  change,
  commitment,
  funding,
  money,
  periods,
  releaseCandidates,
  type Allocation,
  type Budget,
  type Ledger,
  type Registry,
  type Statement,
} from './models';
import { reloadPage } from './reports.store';
import { OperationsApi } from './operations-api';

interface Comparison { charges: string; ledger: string; variance: string; payable: string; estimate: string; pending: string }

@Component({
  selector: 'mb-finance',
  imports: [BudgetChart, LucideRefreshCw],
  templateUrl: './finance.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Finance {
  readonly registry = input.required<Registry>();
  readonly initial = input('');
  readonly refreshVersion = input(0);
  readonly stale = signal(false);
  readonly refresh = output<'manual' | 'afterWrite'>();
  readonly app = signal('');
  readonly periodId = signal('');
  readonly budget = signal<Budget | null>(null);
  readonly statements = signal<Statement[]>([]);
  readonly releasable = computed(() => releaseCandidates(this.statements()));
  readonly ledger = signal<Ledger | null>(null);
  readonly api = inject(OperationsApi);
  readonly session = inject(SessionStore);
  readonly dialog = inject(Dialog);
  readonly funding = funding;
  readonly time = time;
  readonly money = money;
  readonly commitment = commitment;
  readonly statementDraft = signal('');
  readonly allocationDirty = signal(false);
  readonly releaseDrafts = signal<Record<number, string>>({});
  readonly periods = computed(() => periods(this.registry(), this.app()));
  readonly period = computed(() => this.periods().find(p => p.id === this.periodId()) ?? this.budget()?.period);
  readonly kind = signal('Limit');
  readonly kinds = ['Limit', 'Credit', 'Charge', 'Refund', 'Settle', 'Unfreeze'];
  readonly example = '{"account":"123","application":"retail","month":"2026-01-01","revision":1,"currency":"INR",' +
    '"reference":"example-1","lines":[{"key":"base","amount":100}],"discount":5,"adjustment":2,"tax":18,"total":115}';
  private readonly destroy = inject(DestroyRef);
  private readonly stop = NEVER.pipe(takeUntilDestroyed(this.destroy), endWith(undefined));
  private serial = 0;
  private seenRefresh = -1;
  private seenInitial = '';
  private retry?: { key: string; id: string };

  constructor() {
    effect(() => {
      const products = this.registry().products;
      const initial = this.initial();
      const version = this.refreshVersion();
      untracked(() => {
        if (version !== this.seenRefresh || initial !== this.seenInitial) {
          this.seenRefresh = version;
          this.seenInitial = initial;
          void this.load(this.app() || initial || products[0]?.applicationId || '', this.periodId());
        } else this.stale.set(true);
      });
    });
  }

  async load(app: string, periodId = '', cursor = ''): Promise<void> {
    const serial = ++this.serial;
    const epoch = this.session.epoch();
    this.stale.set(true);
    this.selectPeriod(app, periodId);
    try {
      const read = <T>(path: string) => {
        if (!this.session.active(epoch, !this.destroy.destroyed && serial === this.serial)) throw new RequestCancelled();
        return this.api.request<T>(path, 'GET', undefined, '', false, this.stop);
      };
      const budget = app ? await read<Budget>('applications/' + app + '/budget') : null;
      const period = periodId || budget?.period?.id;
      const suffix = cursor ? '&cursor=' + encodeURIComponent(cursor) : '';
      const ledger = period ? await read<Ledger>('applications/' + app + '/ledger?period=' + period + suffix) : null;
      const statements = await read<Statement[]>('statements');
      if (!this.session.active(epoch, !this.destroy.destroyed && serial === this.serial)) return;
      this.budget.set(budget);
      this.ledger.set(ledger);
      this.statements.set(statements);
      this.stale.set(false);
    } catch (error) {
      if (this.session.active(epoch, !this.destroy.destroyed && serial === this.serial)) await this.session.report(error);
    }
  }

  private selectPeriod(app: string, periodId: string): void {
    if (this.app() !== app || this.periodId() !== periodId) {
      this.kind.set('Limit');
      this.allocationDirty.set(false);
      this.ledger.set(null);
      this.budget.set(null);
    }
    this.app.set(app);
    this.periodId.set(periodId);
  }

  edit(form: HTMLFormElement): void {
    const epoch = this.session.epoch();
    const serial = this.serial;
    const b = this.period();
    const f = Object.fromEntries(new FormData(form));
    const kind = String(f['kind']);
    const cap = kind === 'Limit';
    if (b && (b.app !== this.app() || (this.periodId() && b.id !== this.periodId()))) {
      this.session.setNotice('The allocation changed. Refresh before editing.');
      return;
    }
    const body = change(kind, b, f);
    const path = 'applications/' + this.app() + (cap ? '/budget' : '/adjustments');
    const key = path + JSON.stringify(body);
    const operationId = this.retry?.key === key ? this.retry.id : crypto.randomUUID();
    this.retry = { key, id: operationId };
    const method = cap ? 'PUT' : 'POST';
    void this.session.run(async () => {
      const next = await this.api.request<Allocation>(path, method, { ...body, operationId, preview: true },
        operationId, false, this.stop);
      if (!this.session.active(epoch, !this.destroy.destroyed && serial === this.serial)) return;
      const summary = [this.app(), kind, 'Available ' + money(b?.available) + ' → ' + money(next.available),
        'Limit ' + money(next.limit), 'Renewal ' + money(next.renewal), next.paused ? 'Paused' : 'Active', body.reason].join(' · ');
      if (!await this.dialog.ask('Confirm budget change?', summary, ['Cancel', 'Save change'], this.destroy)) return;
      if (!this.session.active(epoch, !this.destroy.destroyed && serial === this.serial)) return;
      const result = await this.api.request<Allocation>(path, method, { ...body, operationId, preview: false },
        operationId, false, this.stop);
      if (!this.session.active(epoch, !this.destroy.destroyed && serial === this.serial)) return;
      this.session.setNotice('Saved · ' + result.app + ' · ' + money(result.available) + ' available · ' + operationId);
      this.retry = undefined;
      this.allocationDirty.set(false);
      this.refresh.emit('afterWrite');
    });
  }

  importStatement(source: string): void {
    const epoch = this.session.epoch();
    const serial = this.serial;
    void this.session.run(async () => {
      const result = await this.api.request<Comparison>('statements/preview', 'POST', source, '', false, this.stop);
      if (!this.session.active(epoch, !this.destroy.destroyed && serial === this.serial)) return;
      const summary = ['Base ' + money(result.charges), 'Ledger ' + money(result.ledger), 'Estimate ' + money(result.estimate),
        'Pending ' + money(result.pending), 'Variance ' + money(result.variance), 'Payable ' + money(result.payable),
        'Unresolved differences freeze the selected product or the entire sender.'].join(' · ');
      if (!await this.dialog.ask('Import statement?', summary, ['Cancel', 'Import'], this.destroy)) return;
      if (!this.session.active(epoch, !this.destroy.destroyed && serial === this.serial)) return;
      await this.api.request('statements', 'POST', source, '', false, this.stop);
      if (!this.session.active(epoch, !this.destroy.destroyed && serial === this.serial)) return;
      this.session.setNotice('Statement recorded.');
      this.statementDraft.set('');
      this.refresh.emit('afterWrite');
    });
  }

  release(item: Statement, reasonText: string): void {
    const epoch = this.session.epoch();
    const serial = this.serial;
    void this.session.run(async () => {
      if (!await this.dialog.ask('Recheck and release?', item.month + ' · ' + (item.application || 'Shared sender') +
        ' · ' + reasonText, ['Cancel', 'Release'], this.destroy)) return;
      if (!this.session.active(epoch, !this.destroy.destroyed && serial === this.serial)) return;
      await this.api.request('statements/' + item.id + '/release', 'POST', { reasonText }, '', false, this.stop);
      if (this.session.active(epoch, !this.destroy.destroyed && serial === this.serial)) {
        this.setReleaseDraft(item.id, '');
        this.refresh.emit('afterWrite');
      }
    });
  }

  setReleaseDraft(id: number, value: string): void {
    const next = { ...this.releaseDrafts() };
    if (value) next[id] = value;
    else delete next[id];
    this.releaseDrafts.set(next);
  }

  async recoverChart(): Promise<void> {
    const activeReleasable = this.releasable();
    let hasReleaseDraft = false;
    for (const [id, text] of Object.entries(this.releaseDrafts())) {
      if (activeReleasable.has(Number(id)) && text.trim()) {
        hasReleaseDraft = true;
        break;
      }
    }
    if (this.statementDraft().trim() || this.allocationDirty() || hasReleaseDraft) {
      const ok = await this.dialog.ask(
        'Reload page to retry chart?',
        'You have unsaved statement, release, or allocation entries. Reloading will discard them.',
        ['Stay', 'Reload and discard'],
        this.destroy,
      );
      if (!ok) return;
    }
    reloadPage();
  }
}
