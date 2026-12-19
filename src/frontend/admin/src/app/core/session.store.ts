import { computed, inject } from '@angular/core';
import { patchState, signalStore, withComputed, withMethods, withState } from '@ngrx/signals';
import { Api, Failure } from './api';
import { Dialog } from '../shared/dialog';
import type { Issue } from '../features/templates/models';

export interface Session {
  login: string;
  expires: string;
  scope: string;
  locales: string[];
  simulation: boolean;
  testRecipient?: string | null;
  testMedia?: string[];
  providerWrites?: boolean;
  freshMinutes: number;
  maxBytes: number;
  csrf: string;
}

interface State {
  account: Omit<Session, 'csrf'> | null;
  environment: string;
  error: string;
  retry: boolean;
  issues: Issue[];
  notice: string;
  activity: string;
  dirty: boolean;
  pending: boolean;
  retryLogout: boolean;
  epoch: number;
}

const initial: State = {
  account: null, environment: '', error: '', retry: false, issues: [], notice: '', activity: '',
  dirty: false, pending: false, retryLogout: false, epoch: 0,
};

export const SessionStore = signalStore(
  { providedIn: 'root' },
  withState(initial),
  withComputed(({ account, environment }) => ({
    label: computed(() => account()?.scope.split(':').filter(Boolean).join(' · ') ?? environment()),
  })),
  withMethods((store, api = inject(Api), dialog = inject(Dialog)) => ({
    reset(retryLogout = false) {
      api.reset();
      // The sign-out endpoint validates the signed-in token even when retrying a failed request.
      if (!retryLogout) api.csrf = '';
      dialog.close();
      patchState(store, { ...initial, epoch: store.epoch() + 1 });
    },
    clear() {
      patchState(store, { error: '', issues: [], retry: false, notice: '' });
    },
    setNotice(notice: string) {
      patchState(store, { notice });
    },
    dirtyState(dirty: boolean) {
      patchState(store, { dirty });
    },
    async login(notice = '') {
      const epoch = store.epoch();
      const data = await api.request<{ csrf: string; environment: string }>('/auth/start');
      if (store.epoch() !== epoch) return;
      api.csrf = data.csrf;
      patchState(store, { environment: data.environment, notice });
    },
    authorize({ csrf, ...account }: Session) {
      api.csrf = csrf;
      patchState(store, { account });
    },
  })),
  withMethods(store => ({
    async report(error: unknown) {
      if (error instanceof Failure && store.account()) {
        if (error.unavailable) store.reset();
        else if (error.status === 401 || (error.status === 403 && error.message === 'Account disabled')) {
          store.reset();
          try {
            await store.login(error.status === 401 ? 'Your session expired. Sign in again. Unsaved edits were lost.'
              : 'This account cannot access Sankrav Messages.');
            return;
          } catch (cause) {
            error = cause;
          }
        }
      }
      const failure = error instanceof Failure ? error : null;
      patchState(store, {
        error: error instanceof Error ? error.message : 'Request failed. Try again.',
        retry: canRetry(failure?.status),
        issues: Array.isArray(failure?.details) ? failure.details : [], notice: '',
      });
    },
  })),
  withMethods(store => ({
    async run(work: () => Promise<void>) {
      if (store.pending()) return;
      store.clear();
      patchState(store, { pending: true });
      const epoch = store.epoch();
      try {
        await work();
      } catch (error) {
        if (store.epoch() === epoch) await store.report(error);
      } finally {
        if (store.epoch() === epoch) patchState(store, { pending: false });
      }
    },
    activityWarning(activity: string) {
      patchState(store, { activity });
    },
    logoutFailed() {
      store.reset(true);
      patchState(store, { retryLogout: true, notice: 'Sign-out could not be confirmed.' });
    },
  })),
);

function canRetry(status?: number): boolean {
  return !status || [409, 429].includes(status) || status >= 500;
}
