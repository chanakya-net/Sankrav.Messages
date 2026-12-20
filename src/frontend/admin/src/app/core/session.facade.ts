import { DestroyRef, inject, Injectable } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { fromEvent, interval, merge } from 'rxjs';
import { requiresLogin, sameAccount } from './access';
import { captureInvitation, invitationError, takeInvitation } from './invitation';
import { Api, Failure } from './api';
import {
  authorizationUrl, clearAttempt, type Completion, completionNotice, consumeAttempt, hasJoinTab, newAttempt, returnPage,
} from './identity-navigation';
import { SessionStore, type Session } from './session.store';
import { Dialog } from '../shared/dialog';

@Injectable({ providedIn: 'root' })
export class SessionFacade {
  readonly state = inject(SessionStore);
  private readonly api = inject(Api);
  private readonly dialog = inject(Dialog);
  private readonly channel = new BroadcastChannel('mb-session');
  private lastActivity = -Infinity;

  constructor() {
    this.channel.onmessage = e => {
      takeInvitation();
      clearAttempt();
      if (e.data === 'signout-pending') {
        history.replaceState(history.state, '', '/sign-in?logout=1');
        this.state.signOutState(false);
      } else {
        const signedOut = e.data === 'signed-out' || e.data === 'signed-out-pending';
        if (signedOut) history.replaceState(history.state, '', '/sign-in');
        this.start(signedOut, e.data === 'signed-out-pending');
      }
    };
    inject(DestroyRef).onDestroy(() => this.channel.close());
    merge(...['input', 'pointerdown', 'keydown'].map(name => fromEvent(document, name)))
      .pipe(takeUntilDestroyed()).subscribe(event => void this.activity(event));
    merge(interval(30000), fromEvent(document, 'visibilitychange'))
      .pipe(takeUntilDestroyed()).subscribe(() => void this.verify());
  }

  receiveInvitation(): void {
    if (location.pathname !== '/join' || !location.hash) return;
    captureInvitation();
    if (this.state.account() || this.state.retryLogout()) takeInvitation();
    else this.start();
  }

  start(signedOut = false, pendingLogout = false): void {
    this.state.reset();
    void this.state.run(async () => {
      if (signedOut) {
        clearAttempt();
        await this.state.login(pendingLogout
          ? 'Signed out here. Shared Sankrav session termination is pending and will retry.'
          : 'Signed out');
      } else await this.initialize();
    });
  }

  private async initialize(): Promise<void> {
    const query = new URLSearchParams(location.search);
    if (location.pathname === '/sign-in' && query.get('logout') === '1') {
      clearAttempt();
      this.state.signOutState(false);
      return;
    }
    if (location.pathname === '/sign-in' && query.get('complete') === '1') {
      history.replaceState(history.state, '', '/sign-in');
      await this.complete();
      return;
    }
    if (location.pathname === '/sign-in' && query.has('error')) {
      if (query.get('error') !== 'mfa_enrollment' || !hasJoinTab()) clearAttempt();
      history.replaceState(history.state, '', '/sign-in');
      const message = query.get('error') === 'mfa_enrollment'
        ? 'Enroll an authenticator in Sankrav Account before signing in to Sankrav Messages.'
        : 'Sign-in could not be completed. Continue again.';
      await this.state.login(message + ' If you were joining, reopen your original invitation link.',
        query.get('error') === 'mfa_enrollment' ? 'enrollment' : undefined);
      return;
    }
    if (location.pathname !== '/join' || !hasJoinTab()) clearAttempt();
    await this.restore();
  }

  private async restore(): Promise<void> {
    const epoch = this.state.epoch();
    try {
      const session = await this.api.request<Session>('/v1/session', 'GET', undefined, true);
      if (epoch !== this.state.epoch()) return;
      this.lastActivity = -Infinity;
      this.state.authorize(session);
      clearAttempt();
      takeInvitation();
    } catch (error) {
      if (error instanceof Failure && requiresLogin(error)) await this.state.login();
      else throw error;
    }
  }

  signIn(forceFresh = false, invitation?: string): void {
    void this.state.run(async () => {
      const epoch = this.state.epoch();
      const attempt = await newAttempt(!invitation ? 'signin' : invitation === 'resume' ? 'resume' : 'join');
      try {
        if (this.state.epoch() !== epoch) {
          attempt.cancel();
          return;
        }
        const bootstrap = await this.api.request<{ csrf: string; accountPortal: string }>('/auth/start', 'GET', undefined, true);
        if (this.state.epoch() !== epoch) {
          attempt.cancel();
          return;
        }
        const result = await this.api.startIdentity<{ navigationUrl: string }>(
          { tabDigest: attempt.digest, returnPage: invitation ? '/join' : returnPage(), forceFresh }, bootstrap.csrf, invitation);
        if (this.state.epoch() !== epoch) {
          attempt.cancel();
          return;
        }
        const target = authorizationUrl(result.navigationUrl, bootstrap.accountPortal);
        // Keep the dirty flag until pagehide so a cancelled navigation leaves the editor intact.
        location.assign(target);
      } catch (error) {
        attempt.cancel();
        if (invitation) throw invitationError(error);
        throw error;
      }
    });
  }

  async reauthenticate(): Promise<void> {
    const dirty = this.state.dirty() ? ' Unsaved edits will be lost when navigating to Sankrav Account.' : '';
    if (!await this.dialog.ask('Verify with Sankrav Account?',
      'After verification, review the action again before confirming.' + dirty, ['Stay', 'Verify'])) return;
    this.signIn(true);
  }

  private async complete(): Promise<void> {
    const epoch = this.state.epoch();
    const tabSecret = consumeAttempt();
    if (!tabSecret) {
      await this.state.login('This sign-in belongs to another tab or has expired. Continue again.');
      return;
    }
    await this.state.login();
    if (epoch !== this.state.epoch()) return;
    let result: Completion;
    try {
      result = await this.api.request<Completion>('/auth/identity/complete', 'POST', { tabSecret });
    } catch (error) {
      if (epoch !== this.state.epoch()) return;
      if (!hasJoinTab() || !(error instanceof Failure) || error.status !== 503) {
        clearAttempt();
        throw error;
      }
      await this.state.login('Sign-in is temporarily unavailable. Reopen the invitation email to try again.', 'unavailable');
      return;
    }
    if (epoch !== this.state.epoch()) return;
    const retry = result.returnPage === '/join' && result.outcome === 'retry';
    if (!retry) clearAttempt();
    if (result.outcome === 'authenticated') {
      history.replaceState(history.state, '', returnPage(result.returnPage));
      await this.restore();
      if (epoch === this.state.epoch()) this.channel.postMessage('changed');
      return;
    }
    await this.state.login(completionNotice(result), retry ? 'unavailable' : undefined);
  }

  async signOut(): Promise<void> {
    if (this.state.pending()) return;
    const retry = this.state.retryLogout();
    const description = 'End the shared Sankrav session on this device across connected products?'
      + (this.state.dirty() ? ' Unsaved edits will be lost.' : '');
    if (!retry && !await this.dialog.ask('Sign out on this device?', description, ['Stay', 'Sign out'])) return;
    takeInvitation();
    clearAttempt();
    history.replaceState(history.state, '', '/sign-in?logout=1');
    this.state.signOutState(true);
    this.channel.postMessage('signout-pending');
    const epoch = this.state.epoch();
    try {
      if (retry) await this.refreshLogoutToken();
      const result = await this.api.request<{ pending: boolean }>('/auth/sign-out', 'POST', {});
      if (this.state.epoch() !== epoch) return;
      this.channel.postMessage(result.pending ? 'signed-out-pending' : 'signed-out');
      history.replaceState(history.state, '', '/sign-in');
      this.start(true, result.pending);
    } catch {
      if (this.state.epoch() === epoch) this.state.signOutState(false);
    }
  }

  private async refreshLogoutToken(): Promise<void> {
    const token = await this.api.request<{ csrf: string }>('/auth/logout-start', 'GET', undefined, true);
    this.api.csrf = token.csrf;
  }

  retryVerification(): void {
    void this.verify();
  }

  private async verify(): Promise<void> {
    const account = this.state.account();
    if (!account || document.hidden) return;
    const epoch = this.state.epoch();
    try {
      const current = await this.api.request<Session>('/v1/session', 'GET', undefined, true);
      if (epoch !== this.state.epoch()) return;
      if (!sameAccount(current, account)) this.start();
      else {
        if (this.state.unavailable()) this.state.clear();
        this.state.authorize(current);
      }
    } catch (error) {
      if (epoch !== this.state.epoch()) return;
      if (!(error instanceof Failure && [401, 403].includes(error.status))) this.state.suspendAccess();
      else await this.state.report(error);
    }
  }

  private async activity(event: Event): Promise<void> {
    if (!this.state.account() || this.state.unavailable() || !event.isTrusted || document.hidden
      || performance.now() - this.lastActivity < 15000) return;
    this.lastActivity = performance.now();
    const epoch = this.state.epoch();
    try {
      await this.api.request('/v1/session/activity', 'POST');
      if (epoch === this.state.epoch()) this.state.activityWarning('');
    } catch (error) {
      if (epoch !== this.state.epoch()) return;
      if (error instanceof Failure && (error.unavailable || [401, 403].includes(error.status))) await this.state.report(error);
      else this.state.activityWarning('Activity could not be confirmed. Save your draft before the session expires.');
    }
  }
}
