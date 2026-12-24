import { CreationSteps } from './creation-steps';
import { bodyWarning, nextVariable } from '../parameters';
import { TestMessage } from '../test-message';
import { JsonPipe, TitleCasePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, DestroyRef, inject, input, linkedSignal, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RevisionHistory } from './revision-history';
import { Dialog } from '../../../shared/dialog';
import { authenticationDraft, editorDraft, fields, unavailableSuggestions } from '../draft';
import { otpAction, variants, type Category, type Draft, type EditorData } from '../models';
import { Publication } from '../publication/publication';
import { CatalogFacade } from '../store/catalog.facade';
import { Buttons } from './buttons';
import { DraftWriter, issueSummary } from './draft-writer';
import { EditorField, languageName } from './editor-field';
import { Review } from './review';
import { messagePreview } from '../message-preview';
import { Otp } from './otp';
import { Variables } from './variables';

@Component({
  selector: 'mb-editor',
  providers: [DraftWriter],
  imports: [TitleCasePipe, RevisionHistory, Otp, EditorField, TestMessage, Buttons, FormsModule, JsonPipe, Variables, Review, Publication],
  templateUrl: './editor.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Editor {
  readonly steps = new CreationSteps();
  readonly data = input.required<EditorData>();
  readonly catalog = inject(CatalogFacade);
  readonly session = this.catalog.session;
  private readonly dialog = inject(Dialog);
  private readonly destroy = inject(DestroyRef);
  readonly draft = linkedSignal(() => editorDraft(this.data()));
  readonly unavailableSuggestions = unavailableSuggestions;
  readonly variants = variants;
  readonly otpDraft = authenticationDraft;
  readonly otpAction = otpAction;
  readonly formats: Record<string, string> = {
    Text: 'Text only', Image: 'Image', Attachment: 'PDF attachment', SecureLink: 'Secure link',
  };
  readonly language = languageName;
  readonly expandedId = signal<string | null>(null);
  readonly writer = inject(DraftWriter);
  readonly editTick = signal(0);
  readonly issues = linkedSignal(() => issueSummary(this.data()));
  readonly view = computed(() => {
    this.editTick();
    const d = this.draft();
    return { ...messagePreview(d), warning: d.authentication ? '' : bodyWarning(d.body, d.named) };
  });
  file?: File;

  private previousMessage?: { draft: Draft; file?: File };
  private previousOtp?: Draft;

  categoryChanged(category: Category): void {
    const current = this.draft();
    if (current.category === category) return;
    if (category === 'AUTHENTICATION') {
      this.previousMessage = { draft: current, file: this.file };
      this.file = undefined;
      const otp = authenticationDraft(current);
      this.draft.set({ ...otp, authentication: this.previousOtp?.authentication ?? otp.authentication,
        body: this.previousOtp?.body ?? otp.body, bodyFields: this.previousOtp?.bodyFields ?? otp.bodyFields });
    } else if (current.category === 'AUTHENTICATION' && this.previousMessage) {
      this.previousOtp = current;
      this.file = this.previousMessage.file;
      const { key, name, purpose, locale, proposed } = current;
      this.draft.set({ ...this.previousMessage.draft, category, key, name, purpose, locale, proposed });
    } else {
      this.draft.set({ ...current, category });
    }
    this.changed();
  }

  changed(): void {
    const draft = this.draft();
    draft.headerFields = fields(draft.header, draft.headerFields);
    if (!draft.authentication) draft.bodyFields = fields(draft.body, draft.bodyFields);
    this.editTick.set(this.editTick() + 1);
    this.session.dirtyState(true);
    this.issues.set('Unsaved changes. Save before submission.');
  }

  variantChanged(): void {
    this.file = undefined;
    if (['Image', 'Attachment'].includes(this.draft().variant)) this.draft().header = '';
    this.changed();
  }

  propose(app: string, selected: boolean): void {
    const draft = this.draft();
    const apps = new Set(draft.proposed);
    if (selected) apps.add(app);
    else apps.delete(app);
    draft.proposed = [...apps];
    this.changed();
  }

  insert(body: HTMLTextAreaElement): void {
    const draft = this.draft();
    const value = '{{' + nextVariable(draft) + '}}';
    body.setRangeText(value, body.selectionStart, body.selectionEnd, 'end');
    body.dispatchEvent(new Event('input', { bubbles: true }));
    body.focus();
  }

  async leave(next: () => void, onStay?: () => void): Promise<void> {
    const epoch = this.session.epoch();
    if (this.session.dirty()) {
      const choice = await this.dialog.ask('Unsaved changes', 'Keep editing or save this version before leaving.',
        ['Stay', 'Discard', 'Save draft'], this.destroy);
      if (!choice || !this.session.active(epoch, !this.destroy.destroyed)) {
        if (!choice && this.session.active(epoch, !this.destroy.destroyed)) onStay?.();
        return;
      }
      if (choice === 2) {
        await this.session.run(async () => {
          const id = await this.writer.persist(this.data(), this.draft(), this.file);
          if (this.session.active(epoch, !this.destroy.destroyed)) this.catalog.committed(id);
        });
        if (this.session.dirty() || !this.session.account()) {
          onStay?.();
          return;
        }
      }
    }
    if (this.session.active(epoch)) next();
  }

  back(): void {
    void this.leave(this.catalog.list.bind(this.catalog));
  }

  switchRevision(select: HTMLSelectElement): void {
    const id = select.value;
    select.value = this.data().saved?.revision.id ?? '';
    void this.leave(() => this.catalog.open(id));
  }

  copy(): void {
    void this.leave(() => this.catalog.create(undefined, this.data().draft));
  }

  validate(panel: HTMLElement): void {
    void this.session.run(async () => {
      const advice = await this.writer.validate(this.data(), this.draft(), this.file);
      this.issues.set('Local checks passed. ' + (advice || 'Meta reviews content after submission.'));
      requestAnimationFrame(() => panel.focus());
    });
  }

  save(): void {
    const epoch = this.session.epoch();
    void this.session.run(async () => {
      const imported = this.data().provider;
      const id = await this.writer.persist(this.data(), this.draft(), this.file);
      if (this.session.active(epoch, !this.destroy.destroyed)) await this.catalog.reopenSaved(id, !!imported);
    });
  }
}
