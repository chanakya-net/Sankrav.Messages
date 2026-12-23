import { token } from './parameters';
import type { Draft, EditorData, Field, Provider, Revision } from './models';

export function blank(locale: string): Draft {
  return {
    category: 'UTILITY', key: '', name: '', purpose: '', locale, variant: 'Text', header: '', body: '', footer: '',
    named: true, headerFields: [], bodyFields: [], buttons: [], proposed: [],
  };
}

export function authenticationDraft(source: Draft, purpose = false): Draft {
  const draft: Draft = {
    ...blank(source.locale), category: 'AUTHENTICATION', key: source.key, name: source.name, purpose: source.purpose,
    proposed: source.proposed, named: false, body: '{{1}}',
    bodyFields: [{ name: '1', type: 'Text', limit: 15, example: '123456' }],
    authentication: { securityRecommendation: true, expirationMinutes: 5 },
  };
  if (purpose) {
    draft.body = 'OTP Code: {{1}}. This is your OTP code for {{2}}. For your security, do not share this code.';
    draft.bodyFields.push({ name: '2', type: 'Text', limit: 60, example: 'Vehicle pickup for JC-1042' });
    draft.authentication = { securityRecommendation: true, expirationMinutes: null, libraryTemplateName: 'verify_otp_usecase' };
  }
  return draft;
}

export function fromInventory(record: Provider): Draft {
  const draft = blank(record.language.replace('_', '-'));
  draft.name = record.name;
  draft.category = record.category ?? 'UTILITY';
  if (draft.category === 'AUTHENTICATION') {
    return { ...authenticationDraft(draft, !!record.authentication?.libraryTemplateName), authentication: record.authentication };
  }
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
  return [r.key, r.draft.category, r.locale, r.variant, 'v' + r.number].join(' · ');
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
  editable.category ??= 'UTILITY';
  editable.proposed = editable.proposed.filter(app => apps.includes(app));
  return editable;
}

export function unavailableSuggestions({ draft, apps }: EditorData): string {
  return draft.proposed.filter(app => !apps.includes(app)).join(', ');
}
