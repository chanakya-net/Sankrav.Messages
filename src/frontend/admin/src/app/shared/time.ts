export function time(date?: string | null): string {
  return date ? new Date(date).toLocaleString(undefined, { timeZone: 'UTC', timeZoneName: 'short' }) : '—';
}
