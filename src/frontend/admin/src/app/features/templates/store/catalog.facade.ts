import { DestroyRef, inject, Injectable } from '@angular/core';
import { Api, Failure } from '../../../core/api';
import { SessionStore } from '../../../core/session.store';
import { blank, fromInventory } from '../draft';
import type { Catalog, Detail, Draft, Impact, Provider, Summary } from '../models';
import { CatalogStore } from './catalog.store';

export const base = (id: string) => '/v1/template-revisions/' + encodeURIComponent(id);

@Injectable()
export class CatalogFacade {
  readonly state = inject(CatalogStore);
  readonly session = inject(SessionStore);
  readonly api = inject(Api);
  private readonly destroy = inject(DestroyRef);

  restore(): void {
    const id = new URLSearchParams(location.search).get('revision');
    if (id && /^[0-9a-f-]{36}$/.test(id)) this.open(id);
    else if (this.session.can('Author') && location.hash === '#otp-library') this.state.show({ kind: 'library', otp: true });
    else this.list();
  }

  private navigate(values: Record<string, string>, clear = false): URLSearchParams {
    const query = new URLSearchParams(clear ? '' : location.search);
    for (const [key, value] of Object.entries(values)) {
      if (value) query.set(key, value);
      else query.delete(key);
    }
    history.replaceState(history.state, '', '/templates' + (query.size ? '?' + query : ''));
    return query;
  }

  list(values: Record<string, string> = {}, clear = false): void {
    void this.session.run(() => this.loadList(values, clear));
  }

  private async loadList(values: Record<string, string> = {}, clear = false): Promise<void> {
    const epoch = this.session.epoch();
    const query = this.navigate({ ...values, revision: '' }, clear);
    const catalog = await this.api.request<Catalog>('/v1/templates?' + query);
    if (!this.session.active(epoch, !this.destroy.destroyed)) return;
    this.state.show({ kind: 'list', catalog, query: Object.fromEntries(query) });
    this.session.dirtyState(false);
  }

  committed(id: string): void {
    this.state.remember(id);
    this.navigate({ revision: '' });
    this.state.show({ kind: 'loading' });
    this.session.dirtyState(false);
  }

  async reopenSaved(id: string, imported: boolean): Promise<void> {
    this.committed(id);
    const epoch = this.session.epoch();
    const notice = imported ? 'Mapping imported. Check eligibility.' : 'Draft saved. No submission was made.';
    this.session.setNotice(notice);
    try {
      await this.load(id);
      if (this.session.active(epoch, !this.destroy.destroyed)) this.session.setNotice(notice);
    } catch (error) {
      if (!this.session.active(epoch, !this.destroy.destroyed)) return;
      try {
        await this.loadList();
      } catch (fallback) {
        await this.session.report(fallback);
      }
      if (!this.session.active(epoch, !this.destroy.destroyed)) return;
      await this.session.report(error);
      if (this.session.active(epoch, !this.destroy.destroyed)) {
        this.session.setNotice(error instanceof Failure && error.message === 'ReauthenticationRequired'
          ? 'Draft saved. Verify to reopen it.' : 'Draft saved. Refresh the template list to reopen it.');
      }
    }
  }

  inventory(): void {
    this.state.show({ kind: 'import' });
    this.search('');
  }

  search(name: string, after?: string): void {
    void this.session.run(async () => {
      const epoch = this.session.epoch();
      const current = this.state.page();
      const query = new URLSearchParams({ approved: 'true' });
      if (name.trim()) query.set('name', name.trim());
      if (after) query.set('after', after);
      const page = await this.api.request<{ items: Provider[]; after: string | null }>('/v1/provider-templates?' + query);
      if (!this.session.active(epoch, !this.destroy.destroyed)) return;
      const previous = after && current.kind === 'import' ? current.results ?? [] : [];
      const rows = new Map([...previous, ...page.items].map(row => [row.id, row]));
      this.state.show({ kind: 'import', name, results: [...rows.values()], after: page.after });
    });
  }

  create(provider?: Provider, copy?: Draft, starter?: Draft): void {
    void this.session.run(async () => {
      const epoch = this.session.epoch();
      const { apps } = await this.api.request<Catalog>('/v1/templates');
      if (!this.session.active(epoch, !this.destroy.destroyed)) return;
      const draft = starter ?? (copy ? structuredClone(copy) : provider
        ? fromInventory(provider) : blank(this.session.account()?.locales[0] ?? ''));
      if (copy && draft.authentication?.otpType === 'ZERO_TAP') draft.authentication.zeroTapTermsAccepted = false;
      this.navigate({ revision: '' });
      this.state.show({ kind: 'editor', data: { apps, draft, copy: !!copy, provider,
        library: starter?.name } });
      this.session.dirtyState(false);
    });
  }

  open(id: string, background = false): void {
    void this.session.run(() => this.load(id, background));
  }

  async load(id: string, background = false, accessNotice = ''): Promise<void> {
    const epoch = this.session.epoch();
    const path = base(id);
    const read = <T>(url: string) => this.api.request<T>(url, 'GET', undefined, background);
    const detail = await read<Detail>(path);
    if (!this.session.active(epoch, !this.destroy.destroyed)) return;
    const [revisions, impact] = await Promise.all([
      read<Summary[]>('/v1/templates/' + encodeURIComponent(detail.revision.key) + '/revisions'),
      read<Impact>(path + '/impact'),
    ]);
    if (!this.session.active(epoch, !this.destroy.destroyed)) return;
    this.navigate({ revision: id });
    const apps = impact.rows.filter(row => row.enabled !== false).map(row => row.applicationId);
    this.state.show({ kind: 'editor', data: {
      apps, draft: detail.revision.draft,
      saved: { ...detail, revisions, impact, accessNotice },
    } });
    this.session.dirtyState(false);
  }
}
