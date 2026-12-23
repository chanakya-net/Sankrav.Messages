import { computed } from '@angular/core';
import { patchState, signalStore, withComputed, withMethods, withState } from '@ngrx/signals';
import type { Catalog, EditorData, Provider } from '../models';

type Page =
  | { kind: 'loading' }
  | { kind: 'list'; catalog: Catalog; query: Record<string, string> }
  | { kind: 'library'; otp: boolean }
  | { kind: 'import'; results?: Provider[]; name?: string; after?: string | null }
  | { kind: 'editor'; data: EditorData };

interface State {
  page: Page;
  lastRow: string;
  list: Extract<Page, { kind: 'list' }> | null;
}

export const CatalogStore = signalStore(
  withState<State>({ page: { kind: 'loading' }, lastRow: '', list: null }),
  withComputed(({ page }) => ({
    offset: computed(() => {
      const current = page();
      return current.kind === 'list' ? Math.max(0, Number(current.query['cursor']) || 0) : 0;
    }),
  })),
  withMethods(store => ({
    show(page: Page) {
      const wizard = page.kind === 'editor' && !page.data.saved && !page.data.copy && !page.data.provider;
      patchState(store, { page, list: page.kind === 'list' ? page : wizard ? store.list() : null });
    },
    remember(lastRow: string) {
      patchState(store, { lastRow });
    },
  })),
);
