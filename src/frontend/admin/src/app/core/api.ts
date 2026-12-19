import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import { firstValueFrom, Subject, takeUntil } from 'rxjs';

export class Failure extends Error {
  constructor(message: string, readonly status: number, readonly details?: unknown, readonly unavailable = false) {
    super(message);
  }
}

@Injectable({ providedIn: 'root' })
export class Api {
  private readonly http = inject(HttpClient);
  private readonly cancel = new Subject<void>();
  csrf = '';

  reset(): void {
    this.cancel.next();
  }

  async request<T>(path: string, method = 'GET', body?: unknown, background = false): Promise<T> {
    const headers: Record<string, string> = { 'X-CSRF': this.csrf };
    if (!background) headers['X-Activity'] = 'user';
    try {
      const response = this.http.request<T>(method, path, { headers, body, cache: 'no-store', redirect: 'error' });
      return await firstValueFrom(response.pipe(takeUntil(this.cancel)));
    } catch (error) {
      if (!(error instanceof HttpErrorResponse)) throw error;
      throw new Failure(error.error?.error || 'Request failed. Try again.', error.status, error.error?.details,
        error.error?.accessUnavailable);
    }
  }
}
