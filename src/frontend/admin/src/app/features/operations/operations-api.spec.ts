import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Subject } from 'rxjs';
import { beforeEach, describe, expect, it } from 'vitest';
import { Api, RequestCancelled } from '../../core/api';
import { OperationsApi } from './operations-api';

describe('protected operations cancellation', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting(), OperationsApi] });
  });

  it('aborts an in-flight export when the shared session resets', async () => {
    const api = TestBed.inject(Api);
    const operations = TestBed.inject(OperationsApi);
    const http = TestBed.inject(HttpTestingController);
    const operation = operations.request('messages/export?scope=synthetic');
    const preparation = http.expectOne('/v1/session/proofs');
    preparation.flush({ grant: 'one-use-grant', expires: 'later' });
    await new Promise(resolve => setTimeout(resolve, 0));
    const exportRequest = http.expectOne('/v1/messages/export?scope=synthetic');
    api.reset();
    await expect(operation).rejects.toBeInstanceOf(RequestCancelled);
    expect(exportRequest.cancelled).toBe(true);
  });

  it('cancels a proof preparation if its finance view is destroyed', async () => {
    const operations = TestBed.inject(OperationsApi);
    const stop = new Subject<void>();
    const http = TestBed.inject(HttpTestingController);
    const operation = operations.request('applications/retail/budget', 'GET', undefined, '', false, stop);
    const preparation = http.expectOne('/v1/session/proofs');
    stop.next();
    await expect(operation).rejects.toBeInstanceOf(RequestCancelled);
    expect(preparation.cancelled).toBe(true);
    http.expectNone('/v1/applications/retail/budget');
  });
});
