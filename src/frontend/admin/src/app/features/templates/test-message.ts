import { ChangeDetectionStrategy, Component, computed, DestroyRef, inject, input, signal } from '@angular/core';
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
  private readonly destroy = inject(DestroyRef);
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
    if (r.stop || r.status !== 'Approved' || r.category !== r.draft.category ||
      !(age >= 0 && age < (this.session.account()?.freshMinutes ?? 0) * 60000)) {
      return 'Refresh approval for this category and revision first.';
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
    const epoch = this.session.epoch();
    const r = this.saved()?.revision;
    const content = r ? 'Use the saved synthetic examples shown in the preview.' : 'Use the standard Meta greeting.';
    const consent = r?.draft.category === 'MARKETING' ? ' Confirm the recipient opted into marketing and has not opted out.' : '';
    const message = 'Send one real WhatsApp message to verified number ' + recipient + ' using ' + this.label() + '? ' + content + consent;
    if (!await this.dialog.ask('Send test message?', message, ['Cancel', 'Send once'], this.destroy)) return;
    if (!this.session.active(epoch, !this.destroy.destroyed)) return;
    const requestId = crypto.randomUUID();
    const body = {
      requestId,
      template: r ? r.draft.category.toLowerCase() : 'hello_world', revision: r?.id ?? null, version: r?.version ?? 0, confirmed: true,
    };
    await this.session.run(async () => {
      const actor = this.session.account()?.sessionId;
      this.receipt.set(null);
      try {
        const receipt = await this.catalog.api.request<Receipt>('/v1/test-messages', 'POST', body);
        if (this.session.active(epoch, !this.destroy.destroyed)
          || (actor && !this.destroy.destroyed && this.session.account()?.sessionId === actor)) this.receipt.set(receipt);
      } catch (error) {
        if (!this.destroy.destroyed && this.session.account()?.sessionId === actor && actor
          && (!(error instanceof Failure) || !error.status || error.status >= 500)) {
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
    const epoch = this.session.epoch();
    void this.session.run(async () => {
      const receipt = await this.catalog.api.request<Receipt>('/v1/test-messages/' + requestId);
      if (this.session.active(epoch, !this.destroy.destroyed)) this.receipt.set(receipt);
    });
  }
}
