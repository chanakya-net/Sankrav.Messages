import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { Failure } from './api';
import { workspaceNavigation } from './section-history';
import { SessionStore, type Session } from './session.store';

const account: Session = {
  login: 'ravi', scope: 'simulation:local', csrf: 'test', expires: 'later', sessionId: 'same',
  role: 'TemplateManager', accessVersion: 1, capabilities: ['Session', 'Templates', 'Summaries'],
  locales: ['en-IN'], maxBytes: 100, freshMinutes: 60, simulation: true,
};

describe('workspace identity boundary', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    history.replaceState(null, '', '/sign-in');
  });
  afterEach(() => history.replaceState(null, '', '/'));

  it('uses the completion URL in the first authenticated read, before rendering', () => {
    const state = TestBed.inject(SessionStore);
    const nav = workspaceNavigation(state.account, state.generation);
    state.reset();
    expect(nav.section()).toBe('templates');
    history.replaceState(null, '', '/usage');
    state.authorize(account);
    expect(nav.section()).toBe('usage');
  });

  it('resets UI even if the browser sees no frame between logout and authorization of the same session', () => {
    const state = TestBed.inject(SessionStore);
    state.reset();
    state.authorize(account);
    const nav = workspaceNavigation(state.account, state.generation);
    nav.section.set('history');
    nav.initial.set('private');
    nav.exceptionApp.set('private');
    nav.deliveryOpen.set(true);
    const generation = state.generation();
    state.suspendAccess();
    state.authorize(account);
    expect(state.generation()).toBe(generation);
    expect(nav.section()).toBe('history');
    expect(nav.initial()).toBe('private');
    state.reset();
    history.replaceState(null, '', '/exceptions');
    state.authorize({ ...account, accessVersion: 2 });
    expect(state.generation()).toBe(generation + 1);
    expect(nav.section()).toBe('exceptions');
    expect(nav.initial()).toBe('');
    expect(nav.exceptionApp()).toBe('');
    expect(nav.deliveryOpen()).toBe(false);
  });

  it.each(['Session changed.', 'Access changed before commit.'])('clears data before rechecking %s', async message => {
    const state = TestBed.inject(SessionStore);
    const http = TestBed.inject(HttpTestingController);
    state.authorize(account);
    state.dirtyState(true);
    const check = state.report(new Failure(message, 403));
    expect(state.account()).toBeNull();
    expect(state.dirty()).toBe(false);
    http.expectOne('/v1/session').flush({ error: 'Account disabled' }, { status: 403, statusText: 'Forbidden' });
    await new Promise(resolve => setTimeout(resolve, 0));
    http.expectOne('/auth/start').flush({ environment: 'simulation', csrf: 'anonymous' });
    await check;
    expect(state.environment()).toBe('simulation');
    expect(state.account()).toBeNull();
    http.verify();
  });
});
