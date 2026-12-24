import {
  ChangeDetectionStrategy, Component, DestroyRef, type ElementRef, inject, output, signal, viewChild,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { SessionStore } from '../../core/session.store';
import type { Product } from './models';
import { ApplicationPricing } from './application-pricing';
import { OperationsApi } from './operations-api';
import { time } from '../../shared/time';

type Mode = 'create' | 'edit' | 'rotate' | 'revoke' | 'activity';
interface Credentials {
  app: string; environment: string; version: number; brokerUser: string; brokerPassword: string;
  encryptionKey: string; manifestToken: string; controlToken: string;
}
interface Activity {
  changes: { at: string; actor: string; action: string; reason: string }[];
  messages: { createdAt: string; purpose: string; state: string; reason: string }[];
}

@Component({
  selector: 'mb-application-dialog',
  imports: [ApplicationPricing, FormsModule],
  templateUrl: './application-dialog.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ApplicationDialog {
  private readonly modal = viewChild.required<ElementRef<HTMLDialogElement>>('modal');
  private readonly pricing = viewChild(ApplicationPricing);
  private readonly api = inject(OperationsApi);
  private readonly destroy = inject(DestroyRef);
  readonly session = inject(SessionStore);
  readonly changed = output<string>();
  readonly credentials = signal<Credentials | null>(null);
  readonly activity = signal<Activity | null>(null);
  readonly mode = signal<Mode>('create');
  readonly pricingFor = signal<{ product?: Product; balance: string | null } | null>(null);
  readonly error = signal('');
  readonly copied = signal('');
  readonly time = time;
  readonly titles = {
    create: 'New application', edit: 'Application settings', rotate: 'Rotate credentials',
    revoke: 'Revoke credentials', activity: 'Application activity',
  };
  id = '';
  name = '';
  description = '';
  reason = '';
  prefixes = '';
  enabled = true;
  manual = false;
  version = 0;
  settingsVersion = 0;
  second?: number;
  day?: number;
  month?: number;

  open(mode: Mode, product?: Product, balance: string | null = null): void {
    this.session.clear();
    this.mode.set(mode);
    this.error.set('');
    this.activity.set(null);
    this.credentials.set(null);
    this.copied.set('');
    this.enabled = product?.enabled ?? true;
    this.populate(product);
    this.pricingFor.set(mode === 'create' || mode === 'edit' ? { product, balance } : null);
    if (mode === 'activity') {
      const epoch = this.session.epoch();
      void this.session.run(async () => {
        const result = await this.api.request<Activity>('applications/' + this.id + '/activity');
        if (!this.session.active(epoch, !this.destroy.destroyed)) return;
        this.activity.set(result);
        this.modal().nativeElement.showModal();
      });
      return;
    }
    this.modal().nativeElement.showModal();
  }

  private populate(product?: Product): void {
    this.name = product?.displayName ?? '';
    this.id = product?.applicationId ?? '';
    this.description = product?.description ?? '';
    this.manual = !!product;
    this.settingsVersion = product?.settingsVersion ?? 0;
    this.version = product?.credentialVersion ?? 0;
    this.populateLimits(product);
    this.reason = '';
  }

  private populateLimits(product?: Product): void {
    this.second = product?.perSecond;
    this.day = product?.perDay;
    this.month = product?.perMonth;
    this.prefixes = product?.prefixes?.join('\n') ?? '';
  }

  suggest(value: string): void {
    if (!this.manual) {
      this.id = value.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+/, '').slice(0, 40).replace(/-+$/, '');
    }
  }

  done(): void {
    this.credentials.set(null);
    this.activity.set(null);
    this.pricingFor.set(null);
    this.modal().nativeElement.close();
  }

  async copy(): Promise<void> {
    try {
      await navigator.clipboard.writeText(JSON.stringify(this.credentials(), null, 2));
      this.copied.set('Copied. Clear your clipboard after storing these credentials.');
    } catch {
      this.copied.set('Clipboard unavailable. Select the credentials and copy them manually.');
    }
  }

  private problem(reason: string): string {
    if (!reason || reason.includes('://')) return 'Enter an audit reason without links.';
    if (this.day && this.month && this.day > this.month) return 'The daily limit cannot exceed the monthly limit.';
    return this.pricing()?.error() ?? '';
  }

  async save(): Promise<void> {
    const mode = this.mode();
    if (mode === 'activity' || this.session.pending() || this.credentials()) return;
    const reason = this.reason.trim();
    const problem = this.problem(reason);
    if (problem) {
      this.error.set(problem);
      return;
    }
    const data = { version: this.version, reason };
    const form = mode === 'rotate' || mode === 'revoke' ? data : {
      ...data, settingsVersion: this.settingsVersion, name: this.name.trim(), description: this.description.trim(), enabled: this.enabled,
      perSecond: this.second, perDay: this.day, perMonth: this.month,
      prefixes: this.prefixes.split('\n').map(value => value.trim()).filter(Boolean),
      pricing: this.pricing()?.value(),
    };
    const epoch = this.session.epoch();
    const id = this.id;
    await this.session.run(async () => {
      const result = await this.api.request<Credentials | null>('applications/' + id + '/' + mode, 'POST', form);
      if (!this.session.active(epoch, !this.destroy.destroyed)) return;
      this.error.set('');
      if (result) this.credentials.set(result);
      else this.done();
      this.changed.emit(id);
    });
    if (!this.session.active(epoch, !this.destroy.destroyed)) return;
    if (this.session.proofRequired()) this.done();
    else if (this.session.error()) this.error.set(this.session.error());
  }
}
