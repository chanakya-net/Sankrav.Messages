import { ChangeDetectionStrategy, Component, computed, DestroyRef, inject, input, linkedSignal } from '@angular/core';
import { Failure } from '../../core/api';
import { Dialog } from '../../shared/dialog';
import { title } from './draft';
import type { EditorData, Revision } from './models';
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
  readonly selectedApplication = input<string>();
  readonly saved = input<EditorData['saved']>();
  readonly targets = computed(() => {
    const saved = this.saved();
    return saved?.impact.rows.filter(row => row.enabled !== false && row.grant?.current === saved.revision.id)
      .map(row => row.applicationId) ?? [];
  });
  readonly application = linkedSignal(() => this.selectedApplication() ?? (this.targets().length === 1 ? this.targets()[0] : ''));
  private readonly catalog = inject(CatalogFacade);
  private readonly dialog = inject(Dialog);
  private readonly destroy = inject(DestroyRef);
  readonly session = this.catalog.session;
  readonly receipt = linkedSignal<Receipt | null>(() => {
    this.application();
    this.saved();
    return null;
  });
  readonly recipient = computed(() => this.session.account()?.testRecipient);
  readonly descriptions = descriptions;
  readonly label = computed(() => {
    const saved = this.saved();
    return saved ? title(saved.revision) : 'hello_world · en-US';
  });

  private approved(r: Revision): boolean {
    const age = Date.now() - Date.parse(r.observed ?? '');
    return !r.stop && r.status === 'Approved' && r.category === r.draft.category &&
      age >= 0 && age < (this.session.account()?.freshMinutes ?? 0) * 60000;
  }

  requirement(): string {
    const saved = this.saved();
    if (!saved) return this.application() === 'metatest' ? '' : 'Choose a published template.';
    const r = saved.revision;
    if (!this.approved(r)) return 'Check the revision and category using Refresh status.';
    if (!this.targets().length) {
      return 'Publish this revision to an enabled application under Application access first.';
    }
    if (!this.targets().includes(this.application())) return 'Choose an application for this test.';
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
    const applicationId = this.application();
    const content = r ? 'Use the saved synthetic examples shown in the preview.' : 'Use the standard Meta greeting.';
    const consent = r?.draft.category === 'MARKETING' ? ' Confirm the recipient opted into marketing and has not opted out.' : '';
    const message = 'Send one real WhatsApp message to verified number ' + recipient + ' using ' + this.label() +
      ' (' + applicationId + ')? ' + content + consent;
    if (!await this.dialog.ask('Send test message?', message, ['Cancel', 'Send once'], this.destroy)) return;
    if (!this.session.active(epoch, !this.destroy.destroyed) || applicationId !== this.application() ||
      r !== this.saved()?.revision || this.requirement()) return;
    await this.send(epoch, applicationId, r);
  }

  private async send(epoch: number, applicationId: string, r?: Revision): Promise<void> {
    const requestId = crypto.randomUUID();
    const body = {
      requestId,
      ...(applicationId === 'metatest' ? {} : { applicationId }),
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
