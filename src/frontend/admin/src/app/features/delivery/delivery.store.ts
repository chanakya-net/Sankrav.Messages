import { patchState, signalStore, withMethods, withState } from '@ngrx/signals';

interface Summary {
  id: string;
  applicationId: string;
  tenantId: string;
  templateRevision: string;
  messageId: string;
  createdAt: string;
  reason?: string;
  state: string;
  processing: string;
  conflict: boolean;
}

export interface Results {
  rows: (Summary & { attempts: number })[];
  more: boolean;
  next?: string;
  resumes?: { actor: string; resumed: string; reason: string }[];
  issues: { match: string; received: string }[];
  asOf: string;
  incident?: { id: string; opened: string; code: number };
}

export interface Detail extends Summary {
  environment?: string;
  destination?: string;
  locale: string;
  policy: string;
  expiresAt: string;
  attempts: { number: number; startedAt: string; result: string; acceptedAt?: string; errorCode?: string;
    providerCode?: number; nextEligibleAt?: string }[];
  facts: { kind: string; providerTime: string; received: string; attempt: number; code?: number }[];
  audit: { actor: string; action: string; reason: string; at: string }[];
  links: { parent: string; child: string; state: string }[];
  callbacks: boolean;
  projected: boolean;
}

export interface Preview {
  decision?: { current: string; proposed: string; attempts: number; facts: number; canRepair: boolean; explanation: string };
  resend: boolean; previewId: string; expires: string; blocker: string;
}

export const DeliveryStore = signalStore(
  withState({ results: null as Results | null, detail: null as Detail | null, preview: null as Preview | null, reason: '' }),
  withMethods(store => ({
    list(results: Results) { patchState(store, { results, detail: null, preview: null, reason: '' }); },
    show(detail: Detail | null) { patchState(store, { detail, preview: null, reason: '' }); },
    setReason(reason: string) { patchState(store, { reason }); },
    previewResult(preview: Preview | null) { patchState(store, { preview, reason: '' }); },
  })),
);


export function focusNext(id: string): void {
  requestAnimationFrame(() => document.getElementById(id)?.focus());
}

export function age(when: string, asOf: string): string {
  const minutes = Math.max(0, Math.floor((Date.parse(asOf) - Date.parse(when)) / 60000));
  if (minutes < 1) return 'Less than one minute old';
  return minutes < 60 ? minutes + ' min old' : Math.floor(minutes / 60) + ' h old';
}

export function nextAction(row: Summary): string {
  if (row.conflict) return 'Compare all provider receipts and linked requests.';
  if (row.state === 'Unknown' || row.state === 'Unverified') return 'Check submission evidence before considering another request.';
  if (row.reason === 'RetryExhausted') return 'Inspect the final refusal. No further retry is scheduled.';
  if (row.state === 'Expired') return 'Request expired. Check whether a new business request is required.';
  if (row.state === 'Suppressed') return 'Review the blocked template, grant or sender policy.';
  return 'Check the provider error and attempt history.';
}
