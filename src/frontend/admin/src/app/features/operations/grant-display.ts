import { time } from '../../shared/time';
import type { Grant } from './models';

function shortRevisionId(id: string): string {
  return id.length > 12 ? id.slice(0, 8) : id;
}

export function describeGrant(grant: Grant): { readonly label: string; readonly tone: 'good' | 'warn' | 'info'; readonly detail: string } {
  const when = grant.effective ? time(grant.effective) : '';
  const status = grant.scheduleStatus?.trim() ?? '';
  if (status.toLowerCase().startsWith('blocked')) {
    const suffix = when ? ` at ${when}` : '';
    return grant.current
      ? { label: `Active (${shortRevisionId(grant.current)})`, tone: 'warn', detail: `${status}${suffix}` }
      : { label: status, tone: 'warn', detail: when ? `Scheduled for ${when}` : 'Scheduled activation blocked' };
  }
  if (grant.current) {
    const detail = grant.scheduled
      ? `${status || 'Scheduled'} ${shortRevisionId(grant.scheduled)}${when ? ' at ' + when : ''}`
      : status;
    return { label: `Active (${shortRevisionId(grant.current)})`, tone: 'good', detail };
  }
  if (grant.scheduled) {
    return {
      label: `${status || 'Scheduled'} (${shortRevisionId(grant.scheduled)})`,
      tone: 'info',
      detail: when ? `Effective ${when}` : '',
    };
  }
  return { label: 'Withdrawn', tone: 'warn', detail: '' };
}
