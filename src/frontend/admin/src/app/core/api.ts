import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import { needsOperationProof } from './operation-policy';
import { EMPTY, EmptyError, firstValueFrom, merge, type Observable, Subject, takeUntil } from 'rxjs';

export class Failure extends Error {
  constructor(message: string, readonly status: number, readonly details?: unknown, readonly unavailable = false) {
    super(message);
  }
}

export class RequestCancelled extends Error {}

export function requiresReauthentication(error: unknown): boolean {
  return error instanceof Failure && error.status === 409 && error.message === 'ReauthenticationRequired';
}

@Injectable({ providedIn: 'root' })
export class Api {
  private readonly http = inject(HttpClient);
  private readonly cancel = new Subject<void>();
  readonly cancelled$ = this.cancel.asObservable();
  private generation = 0;
  csrf = '';

  reset(): void {
    this.generation++;
    this.cancel.next();
  }

  epoch(): number {
    return this.generation;
  }

  requireCurrent(epoch: number): void {
    if (epoch !== this.generation) throw new RequestCancelled();
  }

  private requestData(body: unknown, background: boolean, operation = '', csrf = this.csrf) {
    const headers: Record<string, string> = { 'X-CSRF': csrf };
    if (!background) headers['X-Activity'] = 'user';
    if (operation) headers['Idempotency-Key'] = operation;
    if (typeof body === 'string') headers['Content-Type'] = 'application/json';
    return { headers, body };
  }

  async prepare(path: string, method: string, body?: unknown, background = false, operation = '', cancel?: Observable<void>) {
    const epoch = this.epoch();
    const { headers } = this.requestData(body, background, operation);
    if (!needsOperationProof(method, path)) return { headers, body };
    if (background) throw new Failure('This protected view requires a manual refresh.', 409);

    const serialized = body == null ? null : typeof body === 'string' ? body : JSON.stringify(body);
    const requestId = operation || crypto.randomUUID();
    const proof = await this.send<{ grant: string; expires: string }>('/v1/session/proofs', 'POST',
      this.requestData({ method, target: path, body: serialized, requestId }, background), cancel);
    this.requireCurrent(epoch);
    if (!proof.grant) throw new Failure('Operation authorization was unavailable.', 503, undefined, true);
    headers['X-Operation-Id'] = requestId;
    headers['X-Operation-Proof'] = proof.grant;
    if (serialized !== null) headers['Content-Type'] = 'application/json';
    return { headers, body: serialized };
  }

  async request<T>(path: string, method = 'GET', body?: unknown, background = false): Promise<T> {
    const epoch = this.epoch();
    const prepared = needsOperationProof(method, path)
      ? await this.prepare(path, method, body, background)
      : this.requestData(body, background);
    this.requireCurrent(epoch);
    return await this.send<T>(path, method, prepared);
  }

  startIdentity<T>(body: unknown, anonymousCsrf: string): Promise<T> {
    return this.send<T>('/auth/identity/start', 'POST', this.requestData(body, false, '', anonymousCsrf));
  }

  startInvitation(tabDigest: string, handoff: string, csrf: string): Promise<{ navigationUrl: string }> {
    return this.send('/auth/identity/invitation', 'POST', this.requestData({ tabDigest, handoff }, false, '', csrf));
  }

  private async send<T>(path: string, method: string,
    prepared: { headers: Record<string, string>; body: unknown }, cancel?: Observable<void>): Promise<T> {
    const epoch = this.epoch();
    try {
      const response = this.http.request<T>(method, path, {
        ...prepared, cache: 'no-store', redirect: 'error',
      });
      const result = await firstValueFrom(response.pipe(takeUntil(merge(this.cancelled$, cancel ?? EMPTY))));
      this.requireCurrent(epoch);
      return result;
    } catch (error) {
      if (error instanceof EmptyError) throw new RequestCancelled();
      if (!(error instanceof HttpErrorResponse)) throw error;
      throw new Failure(error.error?.error || 'Request failed. Try again.', error.status, error.error?.details,
        error.error?.accessUnavailable);
    }
  }
}
