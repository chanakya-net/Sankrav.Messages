import { ChangeDetectionStrategy, Component, computed, effect, inject, input, output, signal, untracked } from '@angular/core';
import { LucideRefreshCw } from '@lucide/angular';
import { SessionStore } from '../../core/session.store';
import { Dialog } from '../../shared/dialog';
import { time } from '../../shared/time';
import { BudgetChart } from './charts/budget-chart';
import {
  change,
  commitment,
  current,
  funding,
  grants,
  money,
  periods,
  releaseCandidates,
  type Allocation,
  type Budget,
  type Ledger,
  type Registry,
  type Statement,
} from './models';
import { OperationsApi } from './operations-api';

interface Comparison { charges: string; ledger: string; variance: string; payable: string; estimate: string; pending: string }

@Component({
  selector: 'mb-finance',
  imports: [BudgetChart, LucideRefreshCw],
  templateUrl: './finance.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Finance {
  readonly applications = input.required<boolean>();
  readonly registry = input.required<Registry>();
  readonly initial = input('');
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
  readonly product = computed(() => current(this.registry(), this.app()));
  readonly grants = computed(() => grants(this.registry(), this.app()));
  readonly periods = computed(() => periods(this.registry(), this.app()));
  readonly period = computed(() => this.periods().find(p => p.id === this.periodId()) ?? this.budget()?.period);
  readonly kind = signal('Limit');
  readonly kinds = ['Limit', 'Credit', 'Charge', 'Refund', 'Settle', 'Unfreeze'];
  readonly example = '{"account":"123","application":"retail","month":"2026-01-01","revision":1,"currency":"INR",' +
    '"reference":"example-1","lines":[{"key":"base","amount":100}],"discount":5,"adjustment":2,"tax":18,"total":115}';
  private serial = 0;
  private retry?: { key: string; id: string };

  constructor() {
    effect(() => {
      const products = this.registry().products;
      const initial = this.initial();
      untracked(() => void this.load(this.app() || initial || products[0]?.applicationId || '', this.periodId(), '', true));
    });
  }

  async load(app: string, periodId = '', cursor = '', background = false): Promise<void> {
    const serial = ++this.serial;
    if (this.app() !== app || this.periodId() !== periodId) {
      this.kind.set('Limit');
      this.ledger.set(null);
      this.budget.set(null);
    }
    this.app.set(app);
    this.periodId.set(periodId);
    try {
      const read = <T>(path: string) => this.api.request<T>(path, 'GET', undefined, '', background);
      const budget = app ? await read<Budget>('applications/' + app + '/budget') : null;
      const period = periodId || budget?.period?.id;
      const suffix = cursor ? '&cursor=' + encodeURIComponent(cursor) : '';
      const ledger = period ? await read<Ledger>('applications/' + app + '/ledger?period=' + period + suffix) : null;
      const statements = await read<Statement[]>('statements');
      if (serial !== this.serial) return;
      this.budget.set(budget);
      this.ledger.set(ledger);
      this.statements.set(statements);
    } catch (error) {
      if (serial === this.serial) await this.session.report(error);
    }
  }

  access(app: string, reasonText: string, enabled?: boolean): void {
    const action = enabled == null ? 'Register' : enabled ? 'Enable' : 'Disable';
    void this.session.run(async () => {
      if (!await this.dialog.ask(action + ' ' + app + '?', reasonText, ['Cancel', action])) return;
      const path = 'applications/' + app;
      if (enabled == null) await this.api.request(path + '/register', 'POST', { reasonText });
      else await this.api.request(path + '/access', 'PUT', { enabled, reason: reasonText });
      this.refresh.emit('afterWrite');
    });
  }

  edit(form: HTMLFormElement): void {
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
    const submit = (preview: boolean) => this.api.request<Allocation>(path, cap ? 'PUT' : 'POST',
      { ...body, operationId, preview }, operationId);
    void this.session.run(async () => {
      const next = await submit(true);
      const summary = [this.app(), kind, 'Available ' + money(b?.available) + ' → ' + money(next.available),
        'Limit ' + money(next.limit), 'Renewal ' + money(next.renewal), next.paused ? 'Paused' : 'Active', body.reason].join(' · ');
      if (!await this.dialog.ask('Confirm budget change?', summary, ['Cancel', 'Save change'])) return;
      const result = await submit(false);
      this.session.setNotice('Saved · ' + result.app + ' · ' + money(result.available) + ' available · ' + operationId);
      this.retry = undefined;
      this.refresh.emit('afterWrite');
    });
  }

  importStatement(source: string): void {
    void this.session.run(async () => {
      const result = await this.api.request<Comparison>('statements/preview', 'POST', source);
      const summary = ['Base ' + money(result.charges), 'Ledger ' + money(result.ledger), 'Estimate ' + money(result.estimate),
        'Pending ' + money(result.pending), 'Variance ' + money(result.variance), 'Payable ' + money(result.payable),
        'Unresolved differences freeze the selected product or the entire sender.'].join(' · ');
      if (!await this.dialog.ask('Import statement?', summary, ['Cancel', 'Import'])) return;
      await this.api.request('statements', 'POST', source);
      this.session.setNotice('Statement recorded.');
      this.refresh.emit('afterWrite');
    });
  }

  release(item: Statement, reasonText: string): void {
    void this.session.run(async () => {
      if (!await this.dialog.ask('Recheck and release?', item.month + ' · ' + (item.application || 'Shared sender') +
        ' · ' + reasonText, ['Cancel', 'Release'])) return;
      await this.api.request('statements/' + item.id + '/release', 'POST', { reasonText });
      this.refresh.emit('afterWrite');
    });
  }
}
