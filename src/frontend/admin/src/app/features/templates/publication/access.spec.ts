import { describe, expect, it } from 'vitest';
import { blank } from '../draft';
import type { Grant, Revision } from '../models';
import { outcome, published, unchangedApps, type Selection } from './access';

const revision = { id: 'second', number: 2, draft: blank('en-IN') } as Revision;
const row = (applicationId: string, grant: Partial<Grant> | null, current: number | null = null) =>
  ({ applicationId, current, grant, selected: true, result: '', diff: [] }) as unknown as Selection;

describe('application access', () => {
  it('treats an application as unchanged only without a pending schedule', () => {
    expect(published(row('garage', { current: 'second' }), revision)).toBe(true);
    expect(published(row('garage', null, 2), revision)).toBe(true);
    expect(published(row('garage', { current: 'first' }, 1), revision)).toBe(false);
    expect(published(row('garage', { current: 'second', scheduled: 'third' }), revision)).toBe(false);
  });

  it('lists only ticked applications that publishing would skip', () => {
    const rows = [row('garage', { current: 'second' }), { ...row('retail', { current: 'second' }), selected: false }, row('market', null)];
    expect(unchangedApps(rows, revision)).toEqual(['garage']);
  });

  it('describes each completed change', () => {
    const rows = [row('garage', { current: 'second' }), row('retail', { current: 'second' })];
    expect(outcome('Publish', revision, rows)).toBe('v2 published to garage, retail.');
    expect(outcome('Withdraw', revision, rows)).toBe('Access withdrawn for garage, retail.');
    expect(outcome('Disable', revision, rows)).toBe('Revision 2 disabled.');
    expect(outcome('Retire', revision, [])).toBe('Revision 2 retired.');
  });

  it('separates scheduled applications from those the server published immediately', () => {
    const scheduled = row('garage', { scheduled: 'second', effective: '2030-01-01T06:30:00Z' });
    expect(outcome('Publish', revision, [scheduled])).toMatch(/^v2 scheduled for garage · .*2030/);
    expect(outcome('Publish', revision, [scheduled, row('retail', { current: 'second' })]))
      .toMatch(/^v2 published to retail\. v2 scheduled for garage · .*2030/);
  });
});
