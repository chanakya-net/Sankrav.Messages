import { computed } from '@angular/core';
import { patchState, signalStore, withComputed, withMethods, withState } from '@ngrx/signals';
import type { Catalog, EditorData, Provider } from '../models';

type Page =
  | { kind: 'loading' }
  | { kind: 'list'; catalog: Catalog; query: Record<string, string> }
  | { kind: 'import'; results?: Provider[] }
  | { kind: 'editor'; data: EditorData };

interface State {
  page: Page;
  lastRow: string;
}

export const CatalogStore = signalStore(
  withState<State>({ page: { kind: 'loading' }, lastRow: '' }),
  withComputed(({ page }) => ({
    offset: computed(() => {
      const current = page();
      return current.kind === 'list' ? Math.max(0, Number(current.query['cursor']) || 0) : 0;
    }),
  })),
  withMethods(store => ({
    show(page: Page) {
      patchState(store, { page });
    },
    remember(lastRow: string) {
      patchState(store, { lastRow });
    },
  })),
);
