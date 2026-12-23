import { DestroyRef, inject, Injectable, signal } from '@angular/core';
import { Failure, RequestCancelled } from '../../../core/api';
import { sampleData } from '../draft';
import type { Detail, Draft, EditorData, Issue } from '../models';
import { base, CatalogFacade } from '../store/catalog.facade';

export function issueSummary(data: EditorData): string {
  return data.saved?.issues.map(issue => issue.message).join(' ') ?? '';
}

@Injectable()
export class DraftWriter {
  private readonly catalog = inject(CatalogFacade);
  private readonly session = this.catalog.session;
  readonly conflict = signal<Detail | null>(null);
  private readonly destroy = inject(DestroyRef);

  async validate(data: EditorData, draft: Draft, file?: File): Promise<string | null> {
    const result = await this.catalog.api.request<{ issues: Issue[]; advice?: string }>('/v1/template-preview', 'POST', draft);
    const savedSample = data.saved?.revision.sampleType || file || data.provider;
    const issues = result.issues.filter(issue => issue.field !== 'sample' || !savedSample);
    if (issues.length) throw new Failure('Check these fields before submission.', 422, issues);
    return result.advice ?? null;
  }

  private async attachment(data: EditorData, draft: Draft, file?: File) {
    if (!file || data.provider) return {};
    const sample = await sampleData(file, draft.variant, this.session.account()?.maxBytes ?? 0);
    return { mime: file.type, sample };
  }

  async persist(data: EditorData, draft: Draft, file?: File): Promise<string> {
    const { provider, saved, copy } = data;
    const revision = saved?.revision;
    const epoch = this.session.epoch();
    const media = await this.attachment(data, draft, file);
    if (!this.session.active(epoch, !this.destroy.destroyed)) throw new RequestCancelled();
    const edit = { draft, version: revision?.version ?? 0, ...media };
    const path = revision ? base(revision.id) : copy ? '/v1/templates/' + encodeURIComponent(draft.key) + '/revisions' : '/v1/templates';
    try {
      const result = provider
        ? await this.catalog.api.request<{ id: string }>('/v1/template-imports', 'POST', { name: provider.name, id: provider.id, draft })
        : await this.catalog.api.request<{ id: string }>(path, revision ? 'PUT' : 'POST', edit);
      if (!this.session.active(epoch, !this.destroy.destroyed)) throw new RequestCancelled();
      this.session.dirtyState(false);
      return result.id;
    } catch (error) {
      await this.captureConflict(error, revision?.id, epoch);
      throw error;
    }
  }

  private async captureConflict(error: unknown, revisionId: string | undefined, epoch: number): Promise<void> {
    if (!isVersionConflict(error) || !this.session.active(epoch, !this.destroy.destroyed)) return;
    const other = typeof error.details === 'string' ? error.details : revisionId;
    if (!other) return;
    const detail = await this.catalog.api.request<Detail>(base(other));
    if (this.session.active(epoch, !this.destroy.destroyed)) this.conflict.set(detail);
  }

}

function isVersionConflict(error: unknown): error is Failure {
  return error instanceof Failure && error.status === 409 && error.message !== 'ReauthenticationRequired';
}
