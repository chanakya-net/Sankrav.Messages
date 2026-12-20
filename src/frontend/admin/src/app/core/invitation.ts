import { Failure } from './api';

let credential = '';

export function captureInvitation(): void {
  credential = '';
  if (!/^\/join\/?$/i.test(location.pathname)) return;
  const fragment = location.hash.slice(1);
  history.replaceState(history.state, '', '/join');
  if (/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\.[A-Za-z0-9_-]{43}$/i.test(fragment)) credential = fragment;
}

export function takeInvitation(): string {
  const current = credential;
  credential = '';
  return current;
}

export function invitationError(error: unknown): Error {
  if (error instanceof Failure && error.status === 429) {
    return new Error('Too many attempts. Wait 15 minutes, then reopen your original private link.');
  }
  if (error instanceof Failure && error.status >= 400 && error.status < 500) {
    return new Error('Unable to join. Reopen your latest private link and check the code, or ask for a replacement.');
  }
  return new Error('Sign-in is temporarily unavailable. Try your original private link again later.');
}
