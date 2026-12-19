import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import { firstValueFrom, Subject, takeUntil } from 'rxjs';
import { Api, Failure } from '../../core/api';

const decimals = new Set(['available', 'limit', 'held', 'settled', 'estimate', 'renewal', 'amount', 'before', 'after', 'price',
  'settledDelta', 'ceiling', 'payable', 'variance', 'ledger', 'charges', 'tax', 'discount', 'adjustment']);

// Keep decimal lexemes from the wire, including all eight fractional places.
export function parseResponse(path: string, text: string): unknown {
  const statement = path === 'statements' || path === 'statements/preview';
  return JSON.parse(text, (key: string, value: unknown, context?: { source?: string }) => {
    if (typeof value !== 'number' || !(decimals.has(key) || (statement && key === 'pending'))) return value;
    if (!context?.source) throw new Error('Update your browser for exact decimal support.');
    return context.source;
  });
}

@Injectable()
export class OperationsApi {
  readonly http = inject(HttpClient);
  readonly api = inject(Api);
  readonly stop = new Subject<void>();

  async request<T>(path: string, method = 'GET', body?: unknown, operation = '', background = false): Promise<T> {
    const headers: Record<string, string> = { 'X-CSRF': this.api.csrf };
    if (!background) headers['X-Activity'] = 'user';
    if (operation) headers['Idempotency-Key'] = operation;
    if (typeof body === 'string') headers['Content-Type'] = 'application/json';
    try {
      const response = this.http.request(method, '/v1/' + path, { headers, body,
        cache: 'no-store', redirect: 'error', responseType: 'text' });
      const result = await firstValueFrom(response.pipe(takeUntil(this.stop)));
      return (path.startsWith('messages/export?') ? result : result && parseResponse(path, result)) as T;
    } catch (error) {
      if (!(error instanceof HttpErrorResponse)) throw error;
      let data;
      try {
        data = JSON.parse(error.error);
      } catch {
        data = {};
      }
      throw new Failure(data.error || 'Request failed. Try again.', error.status, undefined, data.accessUnavailable);
    }
  }

  async export(path: string): Promise<void> {
    const text = await this.request<string>('messages/export' + path);
    const link = document.createElement('a');
    link.href = URL.createObjectURL(new Blob(['\ufeff', text], { type: 'text/csv' }));
    link.download = 'usage.csv';
    link.click();
    setTimeout(() => URL.revokeObjectURL(link.href), 1000);
  }
}
