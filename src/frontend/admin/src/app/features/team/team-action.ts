export type Action = 'invite' | 'replace' | 'revoke' | 'disable' | 'restore';
export interface Item {
  kind: 'Member' | 'Invitation';
  id: string;
  alias: string;
  role: 'Admin' | 'TemplateManager';
  state: string;
  creator: string | null;
  maskedEmail?: string | null;
  created: string | null;
  changed: string | null;
  expires: string | null;
  version: number;
  actions: Action[];
  delivery: Delivery;
}
export interface TeamPage {
  items: Item[];
  next: string | null;
  issuanceEnabled: boolean;
  localInbox: string | null;
}
export type Delivery = 'Queued' | 'Submitted' | 'Failed' | 'Cancelled' | null;
export interface TeamResult {
  state: string;
  delivery: Delivery;
  expires?: string;
  maskedEmail?: string | null;
}
export function mailStatus(delivery: Delivery, open = true): string {
  switch (delivery) {
    case 'Queued': return 'Email queued';
    case 'Submitted': return 'Submitted to mail server';
    case 'Cancelled': return 'Email cancelled';
    case 'Failed': return open ? 'Email failed. Replace the invitation to retry.' : 'Email failed';
    default: return '';
  }
}

export const actions = {
  invite: ['Invite Template Manager', 'Create invitation',
    'Sankrav Identity will send one invitation email with a Join link and code.'],
  replace: ['Replace invitation', 'Replace invitation',
    'The old link and code stop working immediately. Enter the new recipient email.'],
  revoke: ['Revoke invitation', 'Revoke invitation', 'The recipient will no longer be able to join with this invitation.'],
  disable: ['Disable access', 'Disable access', 'End all dashboard sessions for this person. Their work and history will be kept.'],
  restore: ['Restore access', 'Restore access', 'The same Template Manager can sign in again with their original account.'],
};

export function teamPath(action: Action, target?: Item): string {
  const prefix = '/v1/team/';
  if (!target) return prefix + 'invitations';
  const group = target.kind === 'Member' ? 'managers' : 'invitations';
  return prefix + group + '/' + encodeURIComponent(target.id) + '/' + action;
}

export function invalidAlias(value: string): string {
  if (!/^[a-z][a-z0-9-]{0,39}$/.test(value)) {
    return 'Start the alias with a lowercase letter. Use 1–40 lowercase letters, digits or hyphens.';
  }
  return ['local-admin', 'provider', 'system'].includes(value) ? 'This alias is reserved. Choose another.' : '';
}

export function invalidReason(value: string): string {
  if (value.trim().length < 4 || value.trim().length > 120) return 'Enter a reason of 4–120 characters.';
  if (/\p{Cc}|@|:\/\/|www\.|[\p{L}\d-]+\.\p{L}{2,}|\b[a-z]+:|\d{1,3}(?:\.\d{1,3}){3}/iu.test(value)) {
    return 'Remove control characters, email addresses and URLs from the reason.';
  }
  return '';
}

const emailPattern = /^[A-Za-z0-9_+%.'-]{1,64}@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+$/;

export function invalidEmail(email: HTMLInputElement, local: boolean): string {
  const value = email.value.trim();
  if (!email.validity.valid || !emailPattern.test(value) || value.length > 254
    || value.startsWith('.') || value.includes('..') || value.includes('.@')) {
    return 'Enter a complete email address for the person you want to invite.';
  }
  if (local && !value.toLowerCase().endsWith('@sankrav.test')) return 'Use an @sankrav.test email address for local testing.';
  return '';
}
