import { computed, inject } from '@angular/core';
import { patchState, signalStore, withComputed, withMethods, withState } from '@ngrx/signals';
import { Api, Failure, RequestCancelled, requiresReauthentication } from './api';
import { can, valid, requiresLogin, denied, sessionProblem } from './access';
import { clearAttempt, hasJoinTab, mailpitLink, portalPage } from './identity-navigation';
import { Dialog } from '../shared/dialog';
import type { Issue } from '../features/templates/models';

export interface Session {
  login: string;
  role: 'Admin' | 'TemplateManager';
  accessVersion: number;
  capabilities: string[];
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

interface Bootstrap {
  csrf: string;
  environment: string;
  accountPortal?: string;
  localInbox?: string | null;
  resumeInvitation?: boolean;
}

interface State {
  account: Omit<Session, 'csrf'> | null;
  environment: string;
  enrollmentPortal: string | null;
  creationPortal: string | null;
  localInbox: string | null;
  resumeInvitation: boolean;
  resumeCallback: boolean;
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
  denied: boolean;
  epoch: number;
  generation: number;
}

const initial: State = {
  account: null, environment: '', enrollmentPortal: null, error: '', retry: false, issues: [], notice: '', activity: '',
  dirty: false, pending: false, unavailable: false, proofRequired: false, retryLogout: false, denied: false, epoch: 0,
  generation: 0, creationPortal: null, localInbox: null, resumeInvitation: false, resumeCallback: false,
};

export const SessionStore = signalStore(
  { providedIn: 'root' },
  withState(initial),
  withComputed(({ account, environment }) => ({
    label: computed(() => account()?.scope.split(':').filter(Boolean).join(' · ') ?? environment()),
  })),
  withMethods((store, api = inject(Api), dialog = inject(Dialog)) => ({
    can(capability: string) {
      return can(store.account(), capability);
    },
    reset(retryLogout = false) {
      api.reset();
      // The sign-out endpoint validates the signed-in token even when retrying a failed request.
      if (!retryLogout) api.csrf = '';
      dialog.close();
      // Reset remounts protected views. A temporary suspension only cancels requests via epoch.
      patchState(store, { ...initial, epoch: store.epoch() + 1, generation: store.generation() + 1 });
    },
    clear() {
      patchState(store, { denied: false, error: '', issues: [], retry: false, notice: '', proofRequired: false });
    },
    setNotice(notice: string) {
      patchState(store, { notice });
    },
    dirtyState(dirty: boolean) {
      patchState(store, { dirty });
    },
    async login(notice = '', joinCallback?: 'enrollment' | 'unavailable') {
      const epoch = store.epoch();
      const data = await api.request<Bootstrap>('/auth/start');
      if (store.epoch() !== epoch) return;
      api.csrf = data.csrf;
      const resumeInvitation = data.resumeInvitation === true && hasJoinTab();
      if (!resumeInvitation && (joinCallback || location.pathname === '/join')) clearAttempt();
      const resumeCallback = !!joinCallback && resumeInvitation;
      if (resumeCallback) {
        history.replaceState(history.state, '', '/join');
        notice = joinCallback === 'unavailable'
          ? 'Sign-in is temporarily unavailable. Your invitation is still open. Try again shortly.' : '';
      }
      patchState(store, {
        environment: data.environment, resumeInvitation, resumeCallback,
        notice,
        enrollmentPortal: portalPage(data.accountPortal, '/Account/Security'),
        creationPortal: portalPage(data.accountPortal, '/Account/Create'),
        localInbox: mailpitLink(data.localInbox),
      });
    },
    authorize({ csrf, ...account }: Session) {
      if (!valid(account)) throw new Failure('Account disabled', 403);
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
  withMethods((store, api = inject(Api)) => ({
    async refreshDenied() {
      store.reset();
      const epoch = store.epoch();
      try {
        const session = await api.request<Session>('/v1/session', 'GET', undefined, true);
        if (store.epoch() !== epoch) return;
        store.authorize(session);
        patchState(store, { denied: true });
      } catch (error) {
        if (store.epoch() !== epoch) return;
        if (error instanceof Failure && [401, 403].includes(error.status)) {
          try {
            await store.login('Sign in to check your access.');
          } catch (cause) {
            if (store.epoch() === epoch) patchState(store, sessionProblem(cause));
          }
        } else {
          patchState(store, { error: 'Access could not be verified.', retry: true });
        }
      }
    },
  })),
  withMethods(store => ({
    async report(error: unknown) {
      if (error instanceof RequestCancelled) return;
      if (error instanceof Failure && store.account()) {
        if (denied(error)) return store.refreshDenied();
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
      patchState(store, sessionProblem(error));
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
    signOutState(pending: boolean) {
      store.reset(true);
      patchState(store, { retryLogout: true, pending,
        notice: pending ? 'Ending this session…' : 'Sign-out could not be confirmed.' });
    },
  })),
);
