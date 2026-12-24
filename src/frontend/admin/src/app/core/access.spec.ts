import { describe, expect, it } from 'vitest';
import { can, navigation, sameAccount, valid } from './access';
import { completionNotice, returnPage } from './identity-navigation';
import { needsOperationProof } from './operation-policy';
import { invalidAlias, invalidReason } from '../features/team/team-action';

const account = {
  login: 'ravi', scope: 'simulation:local', csrf: 'stub', expires: 'later',
  role: 'TemplateManager' as const, accessVersion: 1, capabilities: ['Session', 'Templates', 'Summaries', 'People', 'Finance'],
  sessionId: 'session', locales: ['en-IN'], maxBytes: 100, freshMinutes: 60, simulation: true,
};

describe('dashboard access', () => {
  it('fails closed for unknown roles and rejects privileges beyond the manager role', () => {
    expect(valid({ ...account, role: 'Visitor' as never })).toBe(false);
    expect(valid({ ...account, accessVersion: 0 })).toBe(false);
    expect(valid({ ...account, capabilities: [] })).toBe(false);
    expect(can(account, 'People')).toBe(false);
    expect(can(account, 'Finance')).toBe(false);
    expect(can(account, 'Session')).toBe(true);
    expect(navigation(account).map(([key]) => key)).toEqual(['overview', 'applications', 'templates', 'usage', 'exceptions']);
    expect(navigation({ ...account, role: 'Admin' }).map(([key]) => key)).toContain('meta-rates');
    expect(needsOperationProof('POST', '/v1/meta-rates')).toBe(true);
    expect(needsOperationProof('GET', '/v1/meta-rates')).toBe(false);
  });

  it('invalidates views on role, session, scope, capability or membership changes', () => {
    expect(sameAccount(account, { ...account })).toBe(true);
    for (const change of [{ role: 'Admin' as const }, { scope: 'other' }, { sessionId: 'other' }, { login: 'other' },
      { capabilities: ['Session'] }, { accessVersion: 2 }]) {
      expect(sameAccount(account, { ...account, ...change })).toBe(false);
    }
  });

  it('keeps Admin unlock instructions out of all invitation completions', () => {
    for (const outcome of ['denied', 'retry', 'provisioning', 'pending'] as const) {
      expect(completionNotice({ outcome, returnPage: '/join', reference: 'sensitive' })).not.toMatch(/approv|sensitive/i);
    }
  });

  it('only explicit invitations can initiate a join', () => {
    expect(returnPage('/join')).toBe('/templates');
    expect(returnPage('/people')).toBe('/people');
  });

  it('requires proofs for every people operation', () => {
    expect(needsOperationProof('GET', '/v1/team?alias=ravi')).toBe(true);
    for (const action of ['invitations', 'invitations/id/replace', 'invitations/id/revoke', 'managers/id/restore', 'managers/id/disable']) {
      expect(needsOperationProof('POST', '/v1/team/' + action)).toBe(true);
    }
    expect(needsOperationProof('GET', '/v1/summaries/usage')).toBe(false);
  });

  it('checks alias and reason boundaries before allowing a team command', () => {
    for (const good of ['r', 'ravi-2', 'a'.repeat(40)]) expect(invalidAlias(good)).toBe('');
    for (const bad of ['', 'Ravi', 'a ', '-name', 'a'.repeat(41), 'local-admin', 'system', 'provider']) {
      expect(invalidAlias(bad)).not.toBe('');
    }
    for (const good of ['   Test   ', 'z'.repeat(120)]) expect(invalidReason(good)).toBe('');
    for (const bad of [' ', '  abc ', 'x'.repeat(121), 'user@test.xyz', 'https://example.com', 'www.test.org', 'a\tbc']) {
      expect(invalidReason(bad)).not.toBe('');
    }
  });
});
