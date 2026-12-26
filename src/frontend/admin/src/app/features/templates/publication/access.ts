import { time } from '../../../shared/time';
import type { Draft, Product, Revision } from '../models';

export type Action = 'Publish' | 'Withdraw' | 'Disable' | 'Retire';
export type Selection = Product & { selected: boolean; result: string; readonly diff: readonly (keyof Draft)[] };

const DIFF_KEYS: readonly (keyof Draft)[] =
  ['category', 'authentication', 'header', 'body', 'headerFields', 'bodyFields', 'buttons', 'footer', 'named'];

export function computeDiff(previous: Draft | null, current: Draft): readonly (keyof Draft)[] {
  if (!previous) return [];
  return DIFF_KEYS.filter(key => JSON.stringify(previous[key]) !== JSON.stringify(current[key]));
}

// Publishing over a pending schedule cancels it, so that still counts as a change.
export function published(row: Product, revision: Revision): boolean {
  return row.grant ? row.grant.current === revision.id && !row.grant.scheduled : row.current === revision.number;
}

export function unchangedApps(rows: Selection[], revision: Revision): string[] {
  return rows.filter(row => row.selected && published(row, revision)).map(row => row.applicationId);
}

export function outcome(action: Action, revision: Revision, changed: Selection[]): string {
  const names = (rows: Selection[]) => rows.map(row => row.applicationId).join(', ');
  if (action === 'Withdraw') return 'Access withdrawn for ' + names(changed) + '.';
  if (action !== 'Publish') return 'Revision ' + revision.number + (action === 'Disable' ? ' disabled.' : ' retired.');
  // The server decides per application whether a requested time is still in the future.
  const scheduled = changed.filter(row => row.grant?.scheduled === revision.id);
  const live = changed.filter(row => !scheduled.includes(row));
  return [
    live.length ? 'v' + revision.number + ' published to ' + names(live) + '.' : '',
    scheduled.length ? 'v' + revision.number + ' scheduled for ' + names(scheduled) + ' · ' + time(scheduled[0].grant?.effective) : '',
  ].filter(Boolean).join(' ');
}
