import { Failure } from './api';
import { clearAttempt } from './identity-navigation';

// Null means no fragment. A malformed fragment cannot silently resume an older invitation.
let credential: string | null = null;

export function captureInvitation(): void {
  credential = null;
  if (!/^\/join\/?$/i.test(location.pathname)) return;
  const fragment = location.hash.slice(1);
  history.replaceState(history.state, '', '/join');
  if (!fragment) return;
  clearAttempt();
  credential = /^[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}\.[A-Za-z0-9_-]{43}(?:\.mail)?$/.test(fragment) ? fragment : '';
}

export function takeInvitation(): string | null {
  const current = credential;
  credential = null;
  return current;
}

export function invitationError(error: unknown): Error {
  if (error instanceof Failure && error.status === 429) {
    return new Error('Too many attempts. Wait 15 minutes, then reopen your original private link.');
  }
  if (error instanceof Failure && error.status >= 400 && error.status < 500) {
    return new Error('Unable to join. Reopen your latest invitation email or ask the sender for a replacement.');
  }
  return new Error('Sign-in is temporarily unavailable. Try your original private link again later.');
}
