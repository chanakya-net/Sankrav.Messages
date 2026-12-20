import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { beforeEach, describe, expect, it } from 'vitest';
import { Api, Failure, RequestCancelled } from './api';
import { Dialog } from '../shared/dialog';
import { authorizationUrl } from './identity-navigation';
import { SessionStore } from './session.store';

const access = { role: 'Admin' as const, accessVersion: 1, capabilities: ['Session'] };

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
      ...access, login: 'operator', scope: 'test:local', csrf: 'old', expires: 'later',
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

describe('operation authorization and temporary verification loss', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
  });

  it('sends a prepared proof and the exact serialized reviewed values only after authorization', async () => {
    const api = TestBed.inject(Api);
    const http = TestBed.inject(HttpTestingController);
    api.csrf = 'synthetic-csrf';
    const target = '/v1/template-revisions/aaaaaaaa-bbbb-cccc-dddd-000000000001/submit';
    const pending = api.request(target, 'POST', { version: 5 });
    const preparation = http.expectOne('/v1/session/proofs');
    const body = preparation.request.body;
    expect(body).toMatchObject({ method: 'POST', target, body: '{"version":5}' });
    expect(preparation.request.headers.get('X-CSRF')).toBe('synthetic-csrf');
    preparation.flush({ grant: 'one-use-grant', expires: 'later' });
    await new Promise(resolve => setTimeout(resolve, 0));
    const operation = http.expectOne(target);
    expect(operation.request.body).toBe(body.body);
    expect(operation.request.headers.get('X-Operation-Proof')).toBe('one-use-grant');
    expect(operation.request.headers.get('X-Operation-Id')).toBe(body.requestId);
    operation.flush({});
    await pending;
  });

  it('never prepares a protected operation from a background refresh', async () => {
    const api = TestBed.inject(Api);
    const http = TestBed.inject(HttpTestingController);
    await expect(api.request('/v1/audit', 'GET', undefined, true)).rejects.toMatchObject({ status: 409 });
    http.expectNone('/v1/session/proofs');
    http.expectNone('/v1/audit');
  });

  it('retains unsaved state during temporary verification loss', async () => {
    const store = TestBed.inject(SessionStore);
    const account = {
      ...access, login: 'operator', scope: 'test:local', csrf: 'old', expires: 'later',
      sessionId: 'session', locales: ['en-IN'], maxBytes: 100, freshMinutes: 60, simulation: true,
    };
    store.authorize(account);
    store.dirtyState(true);
    await store.report(new Failure('Identity verification unavailable.', 503, undefined, true));
    expect(store.unavailable()).toBe(true);
    expect(store.dirty()).toBe(true);
    expect(store.account()?.sessionId).toBe(account.sessionId);
    store.authorize(account);
    expect(store.unavailable()).toBe(false);
    expect(store.dirty()).toBe(true);
  });


  it('closes an interactive confirmation and aborts work when access cannot be verified', async () => {
    const store = TestBed.inject(SessionStore);
    store.authorize({
      ...access, login: 'operator', sessionId: 'stable-session', expires: 'later', scope: 'test',
      csrf: 'signed', locales: ['en-IN'], simulation: true, maxBytes: 100, freshMinutes: 60,
    });
    store.dirtyState(true);
    const dialog = TestBed.inject(Dialog);
    const question = dialog.ask('Confirm irreversible operation?', 'Evidence', ['Cancel', 'Confirm']);
    const api = TestBed.inject(Api);
    const request = api.request('/v1/templates');
    const http = TestBed.inject(HttpTestingController).expectOne('/v1/templates');
    store.suspendAccess();
    expect(dialog.question()).toBeNull();
    expect(await question).toBe(0);
    await expect(request).rejects.toBeInstanceOf(RequestCancelled);
    expect(http.cancelled).toBe(true);
    expect(store.dirty()).toBe(true);
    expect(store.account()?.sessionId).toBe('stable-session');
  });

});


describe('identity navigation boundaries', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
  });

  it('scopes anonymous csrf only to initiation without replacing the active csrf', async () => {
    const api = TestBed.inject(Api);
    api.csrf = 'signed-csrf';
    const pending = api.startIdentity({ tabDigest: 'synthetic' }, 'anonymous-csrf');
    const request = TestBed.inject(HttpTestingController).expectOne('/auth/identity/start');
    expect(request.request.headers.get('X-CSRF')).toBe('anonymous-csrf');
    expect(api.csrf).toBe('signed-csrf');
    request.flush({ navigationUrl: 'https://accounts.test/connect/authorize' });
    await pending;
    expect(api.csrf).toBe('signed-csrf');
  });

  it('pins the navigation URL to the configured issuer origin', () => {
    expect(authorizationUrl('https://accounts.test/connect/authorize?state=opaque', 'https://accounts.test'))
      .toBe('https://accounts.test/connect/authorize?state=opaque');
    for (const url of ['https://other.test/connect/authorize', 'http://accounts.test/connect/authorize',
      'https://accounts.test.evil.test/connect/authorize', 'https://user@accounts.test/connect/authorize']) {
      expect(() => authorizationUrl(url, 'https://accounts.test')).toThrow('Sign-in address is invalid.');
    }
  });

  it('clears stale proof instructions on a subsequent ordinary error', async () => {
    const store = TestBed.inject(SessionStore);
    store.authorize({ ...access, login: 'operator', scope: 'test', csrf: 'signed', expires: 'later', locales: [],
      simulation: true, maxBytes: 100, freshMinutes: 60 });
    await store.report(new Failure('ReauthenticationRequired', 409));
    expect(store.proofRequired()).toBe(true);
    await store.report(new Failure('Other version conflict', 409));
    expect(store.proofRequired()).toBe(false);
  });
});
