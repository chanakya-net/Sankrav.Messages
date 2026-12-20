import { computed, inject } from '@angular/core';
import { patchState, signalStore, withComputed, withMethods, withState } from '@ngrx/signals';
import { Api, Failure, RequestCancelled, requiresReauthentication } from './api';
import { portalPage } from './identity-navigation';
import { Dialog } from '../shared/dialog';
import type { Issue } from '../features/templates/models';

export interface Session {
  login: string;
  sessionId?: string;
  accountPortal?: string;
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
  enrollmentPortal: string | null;
  error: string;
  retry: boolean;
  issues: Issue[];
  notice: string;
  activity: string;
  dirty: boolean;
  pending: boolean;
  unavailable: boolean;
  proofRequired: boolean;
  retryLogout: boolean;
  epoch: number;
}

const initial: State = {
  account: null, environment: '', enrollmentPortal: null, error: '', retry: false, issues: [], notice: '', activity: '',
  dirty: false, pending: false, unavailable: false, proofRequired: false, retryLogout: false, epoch: 0,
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
      patchState(store, { error: '', issues: [], retry: false, notice: '', proofRequired: false });
    },
    setNotice(notice: string) {
      patchState(store, { notice });
    },
    dirtyState(dirty: boolean) {
      patchState(store, { dirty });
    },
    async login(notice = '') {
      const epoch = store.epoch();
      const data = await api.request<{ csrf: string; environment: string; accountPortal?: string }>('/auth/start');
      if (store.epoch() !== epoch) return;
      api.csrf = data.csrf;
      patchState(store, { environment: data.environment, notice, enrollmentPortal: portalPage(data.accountPortal, '/Account/Security') });
    },
    authorize({ csrf, ...account }: Session) {
      api.csrf = csrf;
      patchState(store, { account, unavailable: false });
    },
    active(epoch: number, viewCurrent = true) {
      return viewCurrent && store.epoch() === epoch && !!store.account() && !store.unavailable();
    },
    suspendAccess() {
      api.reset();
      dialog.close();
      patchState(store, { epoch: store.epoch() + 1, pending: false, unavailable: true,
        error: 'Identity verification is temporarily unavailable. Your unsaved work is protected.',
        retry: true, proofRequired: false });
    },
  })),
  withMethods(store => ({
    async report(error: unknown) {
      if (error instanceof RequestCancelled) return;
      if (error instanceof Failure && store.account()) {
        if (error.unavailable) {
          store.suspendAccess();
          return;
        }
        if (requiresReauthentication(error)) {
          patchState(store, { error: 'Fresh Sankrav Account verification is required. Review the action again after signing in.',
            proofRequired: true, retry: false, issues: [] });
          return;
        }
        if (requiresLogin(error)) {
          store.reset();
          try {
            await store.login(error.status === 401 ? 'Your session expired. Sign in again. Unsaved edits were lost.'
              : 'This account cannot access Sankrav Messages.');
            return;
          } catch (cause) {
            if (cause instanceof RequestCancelled) return;
            error = cause;
          }
        }
      }
      const failure = error instanceof Failure ? error : null;
      patchState(store, {
        error: error instanceof Error ? error.message : 'Request failed. Try again.',
        retry: canRetry(failure?.status),
        issues: Array.isArray(failure?.details) ? failure.details : [], notice: '', proofRequired: false,
      });
    },
  })),
  withMethods(store => ({
    async run(work: () => Promise<void>) {
      if (store.pending() || store.unavailable()) return;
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
    beginLogout() {
      store.reset(true);
      patchState(store, { retryLogout: true, pending: true, notice: 'Ending this session…' });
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

function requiresLogin(error: Failure): boolean {
  return error.status === 401 || (error.status === 403 && error.message === 'Account disabled');
}
