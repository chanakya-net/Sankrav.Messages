import { DestroyRef, inject, Injectable } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { fromEvent, interval, merge } from 'rxjs';
import { Api, Failure } from './api';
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
    this.channel.onmessage = e => this.start(e.data === 'signed-out');
    inject(DestroyRef).onDestroy(() => this.channel.close());
    merge(...['input', 'pointerdown', 'keydown'].map(name => fromEvent(document, name)))
      .pipe(takeUntilDestroyed()).subscribe(event => void this.activity(event));
    merge(interval(30000), fromEvent(document, 'visibilitychange'))
      .pipe(takeUntilDestroyed()).subscribe(() => void this.verify());
  }

  start(signedOut = false): void {
    this.state.reset();
    void this.state.run(() => signedOut ? this.state.login('Signed out') : this.restore());
  }

  private async restore(): Promise<void> {
    try {
      const session = await this.api.request<Session>('/v1/session');
      this.lastActivity = -Infinity;
      this.state.authorize(session);
    } catch (error) {
      if (error instanceof Failure && error.status === 401) await this.state.login();
      else throw error;
    }
  }

  signIn(account: string, password: string): void {
    void this.state.run(async () => {
      await this.api.request('/auth/sign-in', 'POST', { account, password });
      this.channel.postMessage('changed');
      await this.restore();
    });
  }

  async signOut(): Promise<void> {
    const description = this.state.dirty() ? 'Unsaved edits will be lost.' : 'End this dashboard session?';
    if (!this.state.retryLogout() && !await this.dialog.ask('Sign out?', description, ['Stay', 'Sign out'])) return;
    const epoch = this.state.epoch();
    try {
      await this.api.request('/auth/sign-out', 'POST', {});
      this.channel.postMessage('signed-out');
      history.replaceState(null, '', '/sign-in');
      this.start(true);
    } catch {
      if (this.state.epoch() === epoch) this.state.logoutFailed();
    }
  }

  private async verify(): Promise<void> {
    const account = this.state.account();
    if (!account || document.hidden) return;
    const epoch = this.state.epoch();
    try {
      const current = await this.api.request<Session>('/v1/session', 'GET', undefined, true);
      if (current.login !== account.login || current.expires !== account.expires) this.start();
    } catch (error) {
      if (epoch !== this.state.epoch()) return;
      if (!(error instanceof Failure && [401, 403].includes(error.status))) this.state.reset();
      await this.state.report(error);
    }
  }

  private async activity(event: Event): Promise<void> {
    if (!this.state.account() || !event.isTrusted || document.hidden || performance.now() - this.lastActivity < 15000) return;
    this.lastActivity = performance.now();
    const epoch = this.state.epoch();
    try {
      await this.api.request('/v1/session/activity', 'POST');
      this.state.activityWarning('');
    } catch (error) {
      if (epoch !== this.state.epoch()) return;
      if (error instanceof Failure && (error.unavailable || [401, 403].includes(error.status))) await this.state.report(error);
      else this.state.activityWarning('Activity could not be confirmed. Save your draft before the session expires.');
    }
  }
}
