import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { Failure } from '../../core/api';
import { Dialog } from '../../shared/dialog';
import { title } from './draft';
import type { EditorData } from './models';
import { CatalogFacade } from './store/catalog.facade';

interface Receipt {
  requestId: string;
  dispatchId?: string;
  state: string;
}

const descriptions: Record<string, string> = {
  Queued: 'RabbitMQ confirmed the request. Check status for the worker outcome.',
  Unconfirmed: 'Outcome unknown. Check status before considering another send.',
  Accepted: 'Meta accepted the request. Confirm delivery on the recipient’s phone.',
  Delivered: 'WhatsApp confirmed delivery.',
  Read: 'WhatsApp reported a read receipt.',
  Sent: 'Sent. Delivery remains unconfirmed.',
  Failed: 'Delivery failed. Review the timeline.',
  Unknown: 'WhatsApp may have received this message. Do not resend.',
  Unverified: 'Historical request. Submission could not be verified. Do not resend.',
  Suppressed: 'Submission was blocked. Check the template, grant and sender policy.',
  Expired: 'The request expired before submission.',
  Pending: 'Waiting for processing. Check status again.',
  Held: 'Held for investigation. Do not resend.',
  Blocked: 'The request was blocked. Check the template, grant and test configuration.',
  Rejected: 'The provider rejected the request. Check the test setup.',
};

@Component({
  selector: 'mb-test-message',
  templateUrl: './test-message.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TestMessage {
  readonly saved = input<EditorData['saved']>();
  private readonly catalog = inject(CatalogFacade);
  private readonly dialog = inject(Dialog);
  readonly session = this.catalog.session;
  readonly receipt = signal<Receipt | null>(null);
  readonly recipient = computed(() => this.session.account()?.testRecipient);
  readonly descriptions = descriptions;
  readonly label = computed(() => {
    const saved = this.saved();
    return saved ? title(saved.revision) : 'hello_world · en-US';
  });

  requirement(): string {
    const saved = this.saved();
    if (!saved) return '';
    const r = saved.revision;
    const age = Date.now() - Date.parse(r.observed ?? '');
    if (r.stop || r.status !== 'Approved' || r.category !== 'UTILITY' ||
      !(age >= 0 && age < (this.session.account()?.freshMinutes ?? 0) * 60000)) {
      return 'Refresh approval for this utility revision first.';
    }
    if (!saved.impact.rows.some(row => row.applicationId === 'metatest' && row.grant?.current === r.id)) {
      return 'Publish this revision to metatest first.';
    }
    if (['Image', 'Attachment'].includes(r.variant) && !this.session.account()?.testMedia?.includes(r.variant)) {
      return 'Configure a registered synthetic test file for this format first.';
    }
    return '';
  }

  async confirm(): Promise<void> {
    const recipient = this.recipient();
    if (!recipient || this.requirement() || this.session.pending()) return;
    const r = this.saved()?.revision;
    const content = r ? 'Use the saved synthetic examples shown in the preview.' : 'Use the standard Meta greeting.';
    const message = 'Send one real WhatsApp message to verified number ' + recipient + ' using ' + this.label() + '? ' + content;
    if (!await this.dialog.ask('Send test message?', message, ['Cancel', 'Send once'])) return;
    const requestId = crypto.randomUUID();
    const body = {
      requestId, template: r ? 'utility' : 'hello_world', revision: r?.id ?? null, version: r?.version ?? 0, confirmed: true,
    };
    await this.session.run(async () => {
      this.receipt.set(null);
      try {
        this.receipt.set(await this.catalog.api.request<Receipt>('/v1/test-messages', 'POST', body));
      } catch (error) {
        if (!(error instanceof Failure) || !error.status || error.status >= 500) {
          this.receipt.set({ requestId, state: 'Unconfirmed' });
        }
        throw error;
      }
    });
  }

  timeline(event: Event, id: string): void {
    (event.target as HTMLElement).dispatchEvent(new CustomEvent('timeline', { bubbles: true, detail: id }));
  }

  check(requestId: string): void {
    void this.session.run(async () => {
      this.receipt.set(await this.catalog.api.request<Receipt>('/v1/test-messages/' + requestId));
    });
  }
}
