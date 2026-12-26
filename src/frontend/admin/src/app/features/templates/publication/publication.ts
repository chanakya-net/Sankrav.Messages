import { LucideLayoutGrid, LucideCalendarClock, LucideShieldAlert } from '@lucide/angular';
import { JsonPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, DestroyRef, inject, input, linkedSignal } from '@angular/core';
import { Failure } from '../../../core/api';
import { Dialog } from '../../../shared/dialog';
import { time } from '../../../shared/time';
import { title } from '../draft';
import type { EditorData, Grant } from '../models';
import { base, CatalogFacade } from '../store/catalog.facade';
import { computeDiff, outcome, published, unchangedApps, type Action, type Selection } from './access';

const impactNotice: Partial<Record<Action, string>> = {
  Withdraw: 'Withdrawal blocks waiting messages for all revisions of this variant in the selected applications. ' +
    'Committed sends cannot be recalled.',
  Publish: 'New requests will use this revision. Messages already assigned a revision may still finish.',
};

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
    const { revision, impact, accessNotice } = this.saved();
    return impact.rows.map(row => ({
      ...row,
      // Suggest only proposed applications that still need this revision, and nothing right after a change.
      // Publishing cancels a pending schedule, so scheduled applications always need an explicit tick.
      selected: !accessNotice && revision.draft.proposed.includes(row.applicationId)
        && !row.grant?.scheduled && !published(row, revision),
      result: '',
      diff: computeDiff(row.previous ?? null, revision.draft),
    }));
  });
  readonly feedback = linkedSignal(() => this.saved().accessNotice ?? '');
  readonly selectedCount = computed(() => this.rows().filter(row => row.selected).length);
  readonly unchanged = computed(() => unchangedApps(this.rows(), this.saved().revision));

  select(row: Selection, checked: boolean): void {
    row.selected = checked;
    this.feedback.set('');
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
    this.feedback.set('');
    const reason = input.value.trim();
    if (!reason) {
      input.focus();
      return this.feedback.set('Provide a reason.');
    }
    if (this.session.dirty()) return this.feedback.set('Save your edits first.');
    const stop = action === 'Disable' || action === 'Retire';
    const selected = stop ? this.active()
      : this.rows().filter(row => row.selected && (action !== 'Publish' || !published(row, this.saved().revision)));
    if (!stop && !selected.length) return this.feedback.set('Select at least one application.');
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
      await this.catalog.load(r.id, false, outcome(action, r, selected));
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
