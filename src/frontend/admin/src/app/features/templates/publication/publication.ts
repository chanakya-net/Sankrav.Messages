import { LucideLayoutGrid, LucideCalendarClock, LucideShieldAlert } from '@lucide/angular';
import { JsonPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, DestroyRef, inject, input, linkedSignal } from '@angular/core';
import { Failure } from '../../../core/api';
import { Dialog } from '../../../shared/dialog';
import { time } from '../../../shared/time';
import { title } from '../draft';
import type { Draft, EditorData, Grant, Product } from '../models';
import { base, CatalogFacade } from '../store/catalog.facade';

type Action = 'Publish' | 'Withdraw' | 'Disable' | 'Retire';
const impactNotice: Partial<Record<Action, string>> = {
  Withdraw: 'Withdrawal blocks waiting messages for all revisions of this variant in the selected applications. ' +
    'Committed sends cannot be recalled.',
  Publish: 'New requests will use this revision. Messages already assigned a revision may still finish.',
};

type Selection = Product & { selected: boolean; result: string; readonly diff: readonly (keyof Draft)[] };

const DIFF_KEYS: readonly (keyof Draft)[] =
  ['category', 'authentication', 'header', 'body', 'headerFields', 'bodyFields', 'buttons', 'footer', 'named'];

function computeDiff(previous: Draft | null, current: Draft): readonly (keyof Draft)[] {
  if (!previous) return [];
  return DIFF_KEYS.filter(key => JSON.stringify(previous[key]) !== JSON.stringify(current[key]));
}

@Component({
  selector: 'mb-publication',
  imports: [JsonPipe, LucideLayoutGrid, LucideCalendarClock, LucideShieldAlert],
  templateUrl: './publication.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Publication {
  readonly saved = input.required<NonNullable<EditorData['saved']>>();
  readonly catalog = inject(CatalogFacade);
  readonly session = this.catalog.session;
  private readonly dialog = inject(Dialog);
  private readonly destroy = inject(DestroyRef);
  readonly time = time;

  readonly rows = linkedSignal<Selection[]>(() => {
    const draft = this.saved().revision.draft;
    return this.saved().impact.rows.map(row => ({
      ...row,
      selected: draft.proposed.includes(row.applicationId),
      result: '',
      diff: computeDiff(row.previous ?? null, draft),
    }));
  });
  readonly selectedCount = computed(() => this.rows().filter(row => row.selected).length);

  select(row: Selection, checked: boolean): void {
    row.selected = checked;
    this.rows.update(rows => [...rows]);
  }

  readonly active = computed(() => {
    const id = this.saved().revision.id;
    return this.rows().filter(row => row.grant?.current === id || row.grant?.scheduled === id || row.waiting);
  });

  eligible(): boolean {
    const r = this.saved().revision;
    return !r.stop && r.status === 'Approved' && r.category === r.draft.category
      && Date.now() - Date.parse(r.observed ?? '') < (this.session.account()?.freshMinutes ?? 0) * 60000;
  }

  async change(action: Action, input: HTMLInputElement, when = ''): Promise<void> {
    const reason = input.value.trim();
    if (!reason) {
      input.focus();
      return this.session.setNotice('Provide a reason.');
    }
    if (this.session.dirty()) return this.session.setNotice('Save your edits first.');
    const stop = action === 'Disable' || action === 'Retire';
    const selected = stop ? this.active() : this.rows().filter(row => row.selected);
    if (!stop && !selected.length) return this.session.setNotice('Select at least one application.');
    const apps = selected.map(row => row.applicationId).join(', ');
    const effective = when ? new Date(when).toISOString() : null;
    const scope = stop ? 'All pinned work and active applications including ' + (apps || 'none') : apps;
    const r = this.saved().revision;
    const epoch = this.session.epoch();
    const impact = impactNotice[action];
    const description = [title(r), scope, effective ? time(effective) : 'Immediately', reason, impact].filter(Boolean).join(' · ');
    if (!await this.dialog.ask(action + '?', description, ['Cancel', action], this.destroy)) return;
    if (!this.session.active(epoch, !this.destroy.destroyed)) return;
    await this.session.run(async () => {
      if (stop) {
        await this.catalog.api.request(base(r.id) + '/' + action.toLowerCase(), 'POST', { reason, version: r.version });
      } else {
        for (const row of selected) {
          if (!this.session.active(epoch, !this.destroy.destroyed)) return;
          await this.grant(row, action, reason, effective);
        }
        if (selected.some(row => row.selected)) return;
      }
      if (!this.session.active(epoch, !this.destroy.destroyed)) return;
      await this.catalog.load(r.id);
      if (!this.session.active(epoch, !this.destroy.destroyed)) return;
      this.session.setNotice('Access changes saved.');
    });
  }

  private async grant(row: Selection, action: Action, reason: string, effective: string | null): Promise<void> {
    const r = this.saved().revision;
    const path = '/v1/applications/' + row.applicationId + '/template-grants/' + r.key + '/' + r.locale;
    const epoch = this.session.epoch();
    const change = { revision: r.id, variant: r.variant, version: row.grant?.version ?? 0, action, reason, effective };
    try {
      const grant = await this.catalog.api.request<Grant>(path, 'PUT', change);
      if (!this.session.active(epoch, !this.destroy.destroyed)) return;
      row.grant = grant;
      row.selected = false;
      row.result = 'Saved';
    } catch (error) {
      if (!(error instanceof Failure) || error.unavailable || [401, 403].includes(error.status)
        || error.message === 'ReauthenticationRequired') throw error;
      if (!this.session.active(epoch, !this.destroy.destroyed)) return;
      row.result = error.message;
      await this.session.report(error);
    }
    this.rows.update(rows => [...rows]);
  }
}
