import { token } from './parameters';
import type { Draft, EditorData, Field, Provider, Revision } from './models';

export function blank(locale: string): Draft {
  return {
    key: '', name: '', purpose: '', locale, variant: 'Text', header: '', body: '', footer: '',
    named: true, headerFields: [], bodyFields: [], buttons: [], proposed: [],
  };
}

export function fromInventory(record: Provider): Draft {
  const draft = blank(record.language.replace('_', '-'));
  draft.name = record.name;
  draft.named = record.format === 'NAMED';
  for (const part of record.components) {
    if (part.type === 'HEADER') {
      draft.header = part.text ?? '';
      draft.variant = part.format === 'DOCUMENT' ? 'Attachment' : part.format === 'IMAGE' ? 'Image' : 'Text';
    }
    if (part.type === 'BODY') draft.body = part.text ?? '';
    if (part.type === 'FOOTER') draft.footer = part.text ?? '';
    if (part.type === 'BUTTONS') {
      draft.buttons = (part.buttons ?? []).map((button, index) => ({
        index, type: button.type, label: button.text, prefix: (button.url ?? '').replace(/\{\{1\}\}$/, ''),
        example: '', limit: 128,
      }));
    }
  }
  draft.headerFields = fields(draft.header, []);
  draft.bodyFields = fields(draft.body, []);
  return draft;
}

export function fields(text: string, existing: Field[]): Field[] {
  const names = new Set(Array.from(text.matchAll(token), match => match[1]));
  return Array.from(names, name => existing.find(field => field.name === name) ?? { name, type: 'Text', example: '', limit: 64 });
}

export function preview(text: string, variables: Field[]): string {
  return text.replace(token, (_, name: string) => variables.find(field => field.name === name)?.example || '⟨' + name + '⟩');
}

export function title(r: Revision): string {
  return [r.key, r.locale, r.variant, 'v' + r.number].join(' · ');
}

export function sampleData(file: File, variant: string, maxBytes: number): Promise<string> {
  if (file.size > Math.min(maxBytes, (variant === 'Image' ? 5 : 10) * 1048576)) throw Error('Sample exceeds the allowed size.');
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(String(reader.result).split(',')[1]);
    reader.onerror = () => reject(Error('Cannot read sample'));
    reader.readAsDataURL(file);
  });
}

export function editorDraft({ draft, apps }: EditorData): Draft {
  const editable = structuredClone(draft);
  editable.proposed = editable.proposed.filter(app => apps.includes(app));
  return editable;
}

export function unavailableSuggestions({ draft, apps }: EditorData): string {
  return draft.proposed.filter(app => !apps.includes(app)).join(', ');
}
