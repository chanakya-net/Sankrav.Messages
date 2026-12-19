import { describe, expect, it } from 'vitest';
import { fields, fromInventory, preview, sampleData } from './draft';

describe('utility template editing', () => {
  it('keeps examples by variable name, in display order, without duplicate fields', () => {
    const existing = fields('{{merchant}} {{amount}} {{obsolete}}', []);
    existing[0].example = 'Demo Store';
    existing[1].example = '₹500';
    const body = '{{amount}} at {{merchant}} ({{amount}}) {{reference}}';
    const variables = fields(body, existing);
    expect(variables.map(field => field.name)).toEqual(['amount', 'merchant', 'reference']);
    expect(preview(body, variables)).toBe('₹500 at Demo Store (₹500) ⟨reference⟩');
  });

  it('maps provider components without preserving an example URL suffix', () => {
    const draft = fromInventory({
      id: 'receipt', language: 'en_IN', name: 'Payment', format: 'POSITIONAL',
      components: [
        { type: 'HEADER', text: null, format: 'DOCUMENT', buttons: null },
        { type: 'BODY', text: 'Paid {{1}}', format: null, buttons: null },
        { type: 'BUTTONS', text: null, format: null,
          buttons: [{ type: 'URL', text: 'Receipt', url: 'https://example.org/r/{{1}}' }] },
      ],
    });
    expect(draft).toMatchObject({ locale: 'en-IN', variant: 'Attachment', named: false, body: 'Paid {{1}}' });
    expect(draft.bodyFields[0].name).toBe('1');
    expect(draft.buttons[0]).toMatchObject({ index: 0, prefix: 'https://example.org/r/', example: '' });
  });

  it('rejects an oversized sample before reading it', () => {
    expect(() => sampleData(new File(['abc'], 'file.pdf'), 'Attachment', 2)).toThrow(/exceeds/);
  });
});
