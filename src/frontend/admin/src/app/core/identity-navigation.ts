const tabKey = 'mb.identity.tab';
const joinKey = 'mb.identity.join';
const pages = new Set(['/overview', '/applications', '/templates', '/usage', '/budgets', '/exceptions', '/people']);

export function returnPage(path = location.pathname): string {
  return pages.has(path) ? path : '/templates';
}

function base64Url(bytes: Uint8Array): string {
  return btoa(String.fromCharCode(...bytes)).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

// Only the regular SDK tab proof survives an MFA setup interruption. A same-tab retry
// must match the digest bound to the server's short-lived HttpOnly invitation cookie.
export function hasJoinTab(): boolean {
  return sessionStorage.getItem(joinKey) === '1' && !!sessionStorage.getItem(tabKey);
}

export async function newAttempt(mode: 'join' | 'resume' | 'signin') {
  const secret = mode === 'resume' ? sessionStorage.getItem(tabKey) : base64Url(crypto.getRandomValues(new Uint8Array(32)));
  if (!secret || (mode === 'resume' && !hasJoinTab())) throw new Error('Reopen the invitation email to join.');

  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(secret));
  sessionStorage.setItem(tabKey, secret);
  if (mode === 'signin') sessionStorage.removeItem(joinKey);
  else sessionStorage.setItem(joinKey, '1');
  return {
    digest: base64Url(new Uint8Array(digest)),
    cancel: () => {
      if (sessionStorage.getItem(tabKey) === secret) clearAttempt();
    },
  };
}

export function consumeAttempt(): string | null {
  const secret = sessionStorage.getItem(tabKey);
  if (!hasJoinTab()) clearAttempt();
  return secret;
}

export function clearAttempt(): void {
  sessionStorage.removeItem(tabKey);
  sessionStorage.removeItem(joinKey);
}

export function authorizationUrl(value: string, accountPortal: string): string {
  const url = new URL(value);
  const expected = new URL(accountPortal);
  if (url.protocol !== 'https:' || url.username || url.password || url.hash || url.origin !== expected.origin
    || accountPortal !== expected.origin || expected.protocol !== 'https:') throw new Error('Sign-in address is invalid.');
  return url.href;
}

export function portalPage(origin: string | undefined,
  path: '/Account/Create' | '/Account/Security' | '/Account/Devices'): string | null {
  if (!origin) return null;
  try {
    const url = new URL(origin);
    return url.protocol === 'https:' && !url.username && !url.password ? new URL(path, url.origin).href : null;
  } catch {
    return null;
  }
}

export interface Completion {
  outcome: 'authenticated' | 'pending' | 'denied' | 'provisioning' | 'retry';
  returnPage: string;
  reference?: string;
}

export function completionNotice(result: Completion): string {
  if (result.outcome === 'provisioning') return 'Finishing account setup. Sign in again shortly to continue.';
  if (result.returnPage === '/join') return 'Unable to join. Reopen your latest private link or ask for a replacement.';
  if (result.outcome === 'pending') return 'Admin approval required. Ask the deployment administrator to verify request '
    + (result.reference ?? '(reference unavailable)') + ', then sign in again.';
  if (result.outcome === 'denied') return 'This Sankrav Account cannot access Sankrav Messages.';
  return 'Sign-in could not be completed. Continue with Sankrav Account again.';
}

export function mailpitLink(inbox: string | null | undefined): string | null {
  if (!inbox) return null;
  try {
    const url = new URL(inbox);
    const local = ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname);
    return local && ['https:', 'http:'].includes(url.protocol) && !url.username && !url.password ? url.href : null;
  } catch {
    return null;
  }
}
