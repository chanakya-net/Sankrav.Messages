import type { Draft } from './models';

export const token = /\{\{([a-z0-9_]+)\}\}/g;

// Keep in sync with TemplateSchema.BodyDensity. Count occurrences, not unique field names.
export function bodyWarning(body: string, named: boolean): string {
  if (/[{}]/.test(body.replace(token, ''))) return 'Check variable braces and spelling. Use {{merchant}} or {{1}}.';
  const names = Array.from(body.matchAll(token), match => match[1]);
  if (!names.length) return '';
  if (named && (names.some(name => !/^[a-z][a-z_]{0,39}$/.test(name)) || new Set(names).size !== names.length)) {
    return 'Use unique names with lowercase letters and underscores, starting with a letter.';
  }
  if (!named && names.some((name, i) => name !== String(i + 1))) return 'Number variables in order from 1 without gaps.';
  if (/^\s*\{\{|\}\}\s*$/.test(body)) return 'Add fixed text before the first and after the last variable.';
  if (/\}\}\s*\{\{/.test(body)) return 'Separate adjacent variables with descriptive text.';
  return bodyDensity(body, names.length);
}

function bodyDensity(body: string, count: number): string {
  const words = body.replace(token, ' ').match(/[\p{L}\p{N}][\p{L}\p{M}\p{N}]*/gu)?.length ?? 0;
  const minimum = 2 * count + 1;
  return words < minimum
    ? `Too many variables for this body. Use at least ${minimum} fixed words (currently ${words}) or remove variables.`
    : '';
}

export function nextVariable(draft: Draft): string {
  if (!draft.named) return String(draft.bodyFields.length + 1);
  const used = new Set([...draft.bodyFields, ...draft.headerFields].map(field => field.name));
  let index = 0;
  while (true) {
    let suffix = '';
    for (let n = ++index; n > 0; n = Math.floor((n - 1) / 26)) suffix = String.fromCharCode(97 + (n - 1) % 26) + suffix;
    if (!used.has('value_' + suffix)) return 'value_' + suffix;
  }
}
