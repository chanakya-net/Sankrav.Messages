import { inject, Injectable, signal } from '@angular/core';
import { Failure } from '../../../core/api';
import { sampleData } from '../draft';
import type { Detail, Draft, EditorData, Issue } from '../models';
import { base, CatalogFacade } from '../store/catalog.facade';

@Injectable()
export class DraftWriter {
  private readonly catalog = inject(CatalogFacade);
  private readonly session = this.catalog.session;
  readonly conflict = signal<Detail | null>(null);

  async validate(data: EditorData, draft: Draft, file?: File): Promise<void> {
    const result = await this.catalog.api.request<{ issues: Issue[] }>('/v1/template-preview', 'POST', draft);
    const savedSample = data.saved?.revision.sampleType && !file;
    const issues = result.issues.filter(issue => issue.field !== 'sample' || !savedSample);
    if (issues.length) throw new Failure('Check these fields before submission.', 422, issues);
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
    if (this.session.epoch() !== epoch) throw Error('Session changed');
    const edit = { draft, version: revision?.version ?? 0, ...media };
    const path = revision ? base(revision.id) : copy ? '/v1/templates/' + encodeURIComponent(draft.key) + '/revisions' : '/v1/templates';
    try {
      const result = provider
        ? await this.catalog.api.request<{ id: string }>('/v1/template-imports', 'POST', { name: provider.name, id: provider.id, draft })
        : await this.catalog.api.request<{ id: string }>(path, revision ? 'PUT' : 'POST', edit);
      this.session.dirtyState(false);
      return result.id;
    } catch (error) {
      if (error instanceof Failure && error.status === 409) {
        const other = typeof error.details === 'string' ? error.details : revision?.id;
        if (other) this.conflict.set(await this.catalog.api.request<Detail>(base(other)));
      }
      throw error;
    }
  }
}
