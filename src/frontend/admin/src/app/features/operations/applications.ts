import {
  ChangeDetectionStrategy,
  Component,
  computed,
  DestroyRef,
  inject,
  input,
  linkedSignal,
  output,
  signal,
  viewChild,
  type ElementRef,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { endWith, NEVER } from 'rxjs';
import { SessionStore } from '../../core/session.store';
import { Dialog } from '../../shared/dialog';
import { time } from '../../shared/time';
import { current, grants, money, type Grant, type Registry } from './models';
import { ApplicationDialog } from './application-dialog';
import { OperationsApi } from './operations-api';
import { monthlyBalance } from './pricing';

function hasControlChars(text: string): boolean {
  for (let i = 0; i < text.length; i++) {
    const code = text.charCodeAt(i);
    if (code < 32 || (code >= 127 && code <= 159)) return true;
  }
  return false;
}

export function validateOperatorReason(raw: string, isRegistration: boolean): string {
  const trimmed = raw.trim();
  if (!trimmed) return 'Enter a brief operator reason before continuing.';
  if (trimmed.length > 160) return 'Reason must be 160 characters or fewer.';
  if (hasControlChars(trimmed)) return 'Reason cannot include control characters.';
  if (isRegistration && trimmed.includes('://')) return 'Registration reason cannot include URLs.';
  return '';
}

function shortRevisionId(id: string): string {
  return id.length > 12 ? id.slice(0, 8) : id;
}

export function describeGrant(grant: Grant): { readonly label: string; readonly tone: 'good' | 'warn' | 'info'; readonly detail: string } {
  const when = grant.effective ? time(grant.effective) : '';
  const status = grant.scheduleStatus?.trim() ?? '';
  if (status.toLowerCase().startsWith('blocked')) {
    const suffix = when ? ` at ${when}` : '';
    return grant.current
      ? { label: `Active (${shortRevisionId(grant.current)})`, tone: 'warn', detail: `${status}${suffix}` }
      : { label: status, tone: 'warn', detail: when ? `Scheduled for ${when}` : 'Scheduled activation blocked' };
  }
  if (grant.current) {
    const detail = grant.scheduled
      ? `${status || 'Scheduled'} ${shortRevisionId(grant.scheduled)}${when ? ' at ' + when : ''}`
      : status;
    return { label: `Active (${shortRevisionId(grant.current)})`, tone: 'good', detail };
  }
  if (grant.scheduled) {
    return {
      label: `${status || 'Scheduled'} (${shortRevisionId(grant.scheduled)})`,
      tone: 'info',
      detail: when ? `Effective ${when}` : '',
    };
  }
  return { label: 'Withdrawn', tone: 'warn', detail: '' };
}

@Component({
  selector: 'mb-applications',
  imports: [ApplicationDialog],
  templateUrl: './applications.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Applications {
  readonly registry = input.required<Registry>();
  readonly initial = input('');
  readonly balances = output<string>();
  readonly refresh = output<void>();
  private created = '';
  readonly time = time;
  changed(id: string): void {
    this.created = id;
    this.refresh.emit();
  }
  readonly app = linkedSignal<Registry, string>({
    source: this.registry,
    computation: (registry, previous) => {
      const selected = this.created || previous?.value || this.initial();
      if (registry.products.some(item => item.applicationId === selected)) this.created = '';
      return current(registry, selected)?.applicationId ?? registry.products[0]?.applicationId ?? '';
    },
  });
  readonly accessError = signal('');
  readonly registerError = signal('');
  readonly accessReasonInput = viewChild<ElementRef<HTMLInputElement>>('accessReason');
  readonly product = computed(() => current(this.registry(), this.app()));
  readonly balance = computed(() => monthlyBalance(this.registry(), this.app()));
  readonly money = money;
  readonly grants = computed(() => grants(this.registry(), this.app()).map(g => ({ grant: g, view: describeGrant(g) })));
  readonly unregistered = computed(() => this.registry().configured.filter(id =>
    !this.registry().products.some(product => product.applicationId === id)));
  readonly grantCounts = computed(() => {
    const counts = new Map<string, { active: number; scheduled: number }>();
    for (const item of this.registry().grants) {
      const bucket = counts.get(item.applicationId) ?? { active: 0, scheduled: 0 };
      if (item.current) bucket.active++;
      if (item.scheduled) bucket.scheduled++;
      counts.set(item.applicationId, bucket);
    }
    return counts;
  });
  readonly session = inject(SessionStore);
  private readonly api = inject(OperationsApi);
  private readonly dialog = inject(Dialog);
  private readonly destroy = inject(DestroyRef);
  private readonly stop = NEVER.pipe(takeUntilDestroyed(this.destroy), endWith(undefined));

  selectApp(applicationId: string): void {
    this.app.set(applicationId);
    this.accessError.set('');
    const inputEl = this.accessReasonInput()?.nativeElement;
    if (inputEl) inputEl.value = '';
  }

  access(app: string, reasonInput: HTMLInputElement, enabled?: boolean): void {
    const isRegistration = enabled == null;
    const error = validateOperatorReason(reasonInput.value, isRegistration);
    const errorSignal = isRegistration ? this.registerError : this.accessError;
    if (error) {
      errorSignal.set(error);
      reasonInput.focus();
      return;
    }
    errorSignal.set('');
    const reasonText = reasonInput.value.trim();
    const action = isRegistration ? 'Register' : enabled ? 'Enable' : 'Disable';
    const epoch = this.session.epoch();
    void this.session.run(async () => {
      if (!await this.dialog.ask(action + ' ' + app + '?', reasonText, ['Cancel', action], this.destroy)) return;
      if (!this.session.active(epoch, !this.destroy.destroyed)) return;
      const path = 'applications/' + app;
      if (isRegistration) await this.api.request(path + '/register', 'POST', { reasonText }, '', false, this.stop);
      else await this.api.request(path + '/access', 'PUT', { enabled, reason: reasonText }, '', false, this.stop);
      if (this.session.active(epoch, !this.destroy.destroyed)) {
        reasonInput.value = '';
        this.refresh.emit();
      }
    });
  }
}
