import { Failure } from './api';

// Identity already verified the recipient. Forward its opaque handoff only to the
// SDK invitation endpoint, once, in the same document. Never store or decode it.
let handoff: string | undefined;

export function captureHandoff(): void {
  handoff = undefined;
  if (!/^\/join\/?$/i.test(location.pathname)) return;
  const fragment = location.hash.slice(1);
  history.replaceState(history.state, '', '/join');
  if (/^[A-Za-z0-9_-]{1,1024}$/.test(fragment)) handoff = fragment;
}

export function takeHandoff(): string | undefined {
  const current = handoff;
  handoff = undefined;
  return current;
}

export function invitationError(error: unknown): Error {
  if (error instanceof Failure && error.status === 429) {
    return new Error('Too many attempts. Wait a few minutes, then reopen the invitation email.');
  }
  if (error instanceof Failure && error.status === 409) {
    return new Error('Check which account is signed in. Sign out before joining with a different account.');
  }
  if (error instanceof Failure && error.status >= 400 && error.status < 500) {
    return new Error('Invitation unavailable. Reopen the latest invitation email or ask the sender for a replacement.');
  }
  return new Error('Sign-in is temporarily unavailable. Reopen the invitation email to try again later.');
}
