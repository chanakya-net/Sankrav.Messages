const tabKey = 'mb.identity.tab';
const pages = new Set(['/overview', '/applications', '/templates', '/test-send', '/usage', '/budgets', '/meta-rates', '/exceptions',
  '/people']);

export function returnPage(path = location.pathname): string {
  return pages.has(path) ? path : '/templates';
}

function base64Url(bytes: Uint8Array): string {
  return btoa(String.fromCharCode(...bytes)).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

export async function newAttempt() {
  const secret = base64Url(crypto.getRandomValues(new Uint8Array(32)));
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(secret));
  sessionStorage.setItem(tabKey, secret);
  return {
    digest: base64Url(new Uint8Array(digest)),
    cancel: () => {
      if (sessionStorage.getItem(tabKey) === secret) clearAttempt();
    },
  };
}

export function consumeAttempt(): string | null {
  const secret = sessionStorage.getItem(tabKey);
  clearAttempt();
  return secret;
}

export function clearAttempt(): void {
  sessionStorage.removeItem(tabKey);
}

export function authorizationUrl(value: string, accountPortal: string): string {
  const url = new URL(value);
  const expected = new URL(accountPortal);
  if (url.protocol !== 'https:' || url.username || url.password || url.hash || url.origin !== expected.origin
    || accountPortal !== expected.origin || expected.protocol !== 'https:') throw new Error('Sign-in address is invalid.');
  return url.href;
}

export function portalPage(origin: string | undefined, path: '/Account/Security' | '/Account/Devices'): string | null {
  if (!origin) return null;
  try {
    const url = new URL(origin);
    return url.protocol === 'https:' && !url.username && !url.password ? new URL(path, url.origin).href : null;
  } catch {
    return null;
  }
}

export interface Completion {
  outcome: 'authenticated' | 'pending' | 'denied' | 'provisioning' | 'retry' | 'verified' | 'verification-pending';
  returnPage: string;
  reference?: string;
}

export function completionNotice(result: Completion): string {
  if (result.outcome === 'provisioning') return 'Finishing account setup. Sign in again shortly to continue.';
  if (result.returnPage === '/join') {
    if (result.outcome === 'retry') return 'Sign-in is temporarily unavailable. Reopen the invitation email to try again.';
    return 'Messaging access could not be granted. Reopen your latest invitation email or ask for a replacement.';
  }
  if (result.outcome === 'verification-pending') {
    return 'Connection test only. Ask the deployment administrator to verify request '
      + (result.reference ?? '(reference unavailable)') + ' within 10 minutes, then sign in again.';
  }
  if (result.outcome === 'verified') {
    return 'Identity connection verified. This test account has no access to Messages. Return to Identity Admin.';
  }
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
