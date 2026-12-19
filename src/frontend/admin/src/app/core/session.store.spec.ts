import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { beforeEach, describe, expect, it } from 'vitest';
import { Api, Failure } from './api';
import { SessionStore } from './session.store';

describe('operator session', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
  });

  it('cancels pending work and clears protected state on reset', async () => {
    const store = TestBed.inject(SessionStore);
    const api = TestBed.inject(Api);
    store.dirtyState(true);
    api.csrf = 'temporary';
    const pending = store.run(async () => {
      await api.request('/v1/templates');
      store.setNotice('stale result');
    });
    const request = TestBed.inject(HttpTestingController).expectOne('/v1/templates');
    expect(request.request.headers.get('X-CSRF')).toBe('temporary');
    store.reset();
    await pending;
    expect(request.cancelled).toBe(true);
    expect(api.csrf).toBe('');
    expect(store.dirty()).toBe(false);
    expect(store.pending()).toBe(false);
    expect(store.error()).toBe('');
    expect(store.notice()).toBe('');
  });

  it('keeps background reads from extending idle time', async () => {
    const pending = TestBed.inject(Api).request('/v1/session', 'GET', undefined, true);
    const request = TestBed.inject(HttpTestingController).expectOne('/v1/session');
    expect(request.request.headers.has('X-Activity')).toBe(false);
    request.flush({});
    await pending;
  });

  it('clears a disabled account and restores the sign-in screen', async () => {
    const store = TestBed.inject(SessionStore);
    store.authorize({
      login: 'operator', scope: 'test:local', csrf: 'old', expires: 'later',
      locales: ['en-IN'], maxBytes: 100, freshMinutes: 60, simulation: true,
    });
    const pending = store.report(new Failure('Account disabled', 403));
    expect(store.account()).toBeNull();
    TestBed.inject(HttpTestingController).expectOne('/auth/start').flush({ environment: 'test', csrf: 'fresh' });
    await pending;
    expect(store.label()).toBe('test');
    expect(store.notice()).toContain('cannot access');
  });
});
