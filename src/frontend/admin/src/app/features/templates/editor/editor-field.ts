import { ChangeDetectionStrategy, Component, input, signal } from '@angular/core';
import { LucideCircleQuestionMark } from '@lucide/angular';

@Component({
  selector: 'mb-editor-field',
  imports: [LucideCircleQuestionMark],
  templateUrl: './editor-field.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class EditorField {
  readonly field = input.required<string>();
  readonly label = input.required<string>();
  readonly expanded = signal(false);
}

const languages = new Intl.DisplayNames(['en'], { type: 'language' });

export function languageName(locale: string): string {
  try {
    return languages.of(locale.replace('_', '-')) ?? locale;
  } catch {
    return locale;
  }
}
