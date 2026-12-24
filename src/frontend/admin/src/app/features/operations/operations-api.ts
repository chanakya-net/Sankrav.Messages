import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { DestroyRef, inject, Injectable } from '@angular/core';
import { EMPTY, EmptyError, firstValueFrom, merge, type Observable, Subject, takeUntil } from 'rxjs';
import { Api, Failure, RequestCancelled } from '../../core/api';

const decimals = new Set(['available', 'limit', 'held', 'settled', 'estimate', 'renewal', 'amount', 'before', 'after', 'price',
  'settledDelta', 'ceiling', 'cost', 'costTax', 'minimum', 'taxPercent', 'utilityPrice', 'authenticationPrice', 'marketingPrice',
  'payable', 'variance', 'ledger', 'charges', 'tax', 'discount', 'adjustment']);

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
  private readonly stop = new Subject<void>();
  private stopped = false;

  constructor() {
    inject(DestroyRef).onDestroy(() => {
      this.stopped = true;
      this.stop.next();
      this.stop.complete();
    });
  }

  private ensureCurrent(epoch: number, active = true): void {
    if (this.stopped || !active) throw new RequestCancelled();
    this.api.requireCurrent(epoch);
  }

  async request<T>(path: string, method = 'GET', body?: unknown, operation = '', background = false,
    cancel?: Observable<void>): Promise<T> {
    const epoch = this.api.epoch();
    this.ensureCurrent(epoch);
    const stopped = merge(this.stop, this.api.cancelled$, cancel ?? EMPTY);
    let active = true;
    const lifetime = stopped.subscribe(() => {
      active = false;
    });
    try {
      const prepared = await this.api.prepare('/v1/' + path, method, body, background, operation, stopped);
      this.ensureCurrent(epoch, active);
      const response = this.http.request(method, '/v1/' + path, { ...prepared,
        cache: 'no-store', redirect: 'error', responseType: 'text' });
      const result = await firstValueFrom(response.pipe(takeUntil(stopped)));
      this.ensureCurrent(epoch, active);
      return (path.startsWith('messages/export?') ? result : result && parseResponse(path, result)) as T;
    } catch (error) {
      if (error instanceof EmptyError) throw new RequestCancelled();
      if (!(error instanceof HttpErrorResponse)) throw error;
      let data;
      try {
        data = JSON.parse(error.error);
      } catch {
        data = {};
      }
      throw new Failure(data.error || 'Request failed. Try again.', error.status, undefined, data.accessUnavailable);
    } finally {
      lifetime.unsubscribe();
    }
  }

  async export(path: string): Promise<void> {
    const epoch = this.api.epoch();
    const text = await this.request<string>('messages/export' + path);
    this.ensureCurrent(epoch);
    const link = document.createElement('a');
    link.href = URL.createObjectURL(new Blob(['\ufeff', text], { type: 'text/csv' }));
    link.download = 'usage.csv';
    link.click();
    setTimeout(() => URL.revokeObjectURL(link.href), 1000);
  }
}
