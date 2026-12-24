import { Failure } from './api';
import type { Session } from './session.store';

export const sections = [
  ['test-send', 'Test send'],
  ['overview', 'Overview'],
  ['applications', 'Applications'],
  ['templates', 'Templates'],
  ['usage', 'Usage and history'],
  ['budgets', 'Budgets and reconciliation'],
  ['meta-rates', 'Meta rates'],
  ['exceptions', 'Exceptions and audit'],
  ['people', 'People and access'],
] as const;

type Account = Omit<Session, 'csrf'>;
const shared = new Set(['Session', 'Templates', 'Author', 'Review', 'Summaries']);

export function can(account: Account | null, capability: string): boolean {
  return !!account && (account.role === 'Admin' || (account.role === 'TemplateManager' && shared.has(capability)))
    && account.capabilities.includes(capability);
}

export function valid(account: Account): boolean {
  return Number.isSafeInteger(account.accessVersion) && account.accessVersion > 0
    && Array.isArray(account.capabilities) && can(account, 'Session');
}

export function sameAccount(current: Account, previous: Account): boolean {
  return current.login === previous.login && current.scope === previous.scope
    && current.accessVersion === previous.accessVersion && current.role === previous.role
    && JSON.stringify(current.capabilities) === JSON.stringify(previous.capabilities)
    && (current.sessionId ?? current.expires) === (previous.sessionId ?? previous.expires);
}

export function canTest(account: Account | null): boolean {
  return !!account?.testRecipient && can(account, 'Test') && can(account, 'Templates');
}

export function navigation(account: Account | null): [string, string][] {
  const choices: [string, string][] = [];
  for (const [key, label] of sections) {
    if (key === 'test-send') continue;
    if (key === 'templates' && !can(account, 'Templates')) continue;
    if (key === 'people' && !can(account, 'People')) continue;
    if ((key === 'budgets' || key === 'meta-rates') && !can(account, 'Finance')) continue;
    if (!['templates', 'people', 'budgets', 'meta-rates'].includes(key) && !can(account, 'Summaries')) continue;
    choices.push([key, key === 'exceptions' && !can(account, 'Reports') ? 'Exceptions' : label]);
  }
  return choices;
}

export function sectionFromLocation(): string {
  const segment = location.pathname.replace(/^\/+|\/+$/g, '').split('/')[0] ?? '';
  return segment === 'join' || sections.some(([key]) => key === segment) ? segment : 'templates';
}

export function denied(error: Failure): boolean {
  return error.status === 403 &&
    ['PermissionDenied', 'Session changed.', 'Access changed before commit.'].includes(error.message);
}

export function requiresLogin(error: Failure): boolean {
  return error.status === 401 || (error.status === 403 && error.message === 'Account disabled');
}

export function sessionProblem(error: unknown) {
  const failure = error instanceof Failure ? error : null;
  const status = failure?.status;
  return {
    error: error instanceof Error ? error.message : 'Request failed. Try again.',
    retry: !status || [409, 429].includes(status) || status >= 500,
    issues: Array.isArray(failure?.details) ? failure.details : [], notice: '', proofRequired: false,
  };
}
