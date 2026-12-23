import { ChangeDetectionStrategy, Component, computed, DestroyRef, inject, input, linkedSignal, signal } from '@angular/core';
import { languageName } from './editor/editor-field';
import type { LibraryItem } from './models';
import { CatalogFacade } from './store/catalog.facade';

@Component({
  selector: 'mb-library',
  templateUrl: './library.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Library {
  readonly catalog = inject(CatalogFacade);
  readonly session = this.catalog.session;
  private readonly destroy = inject(DestroyRef);
  readonly otp = input(false);
  readonly categories = ['UTILITY', 'AUTHENTICATION'] as const;
  readonly category = linkedSignal(() => this.otp() ? 'AUTHENTICATION' : 'UTILITY');
  readonly locale = signal(this.session.account()?.locales[0] ?? '');
  readonly rows = signal<LibraryItem[] | null>(null);
  readonly search = signal('');
  readonly language = languageName;
  readonly group = computed(() => (this.rows() ?? []).filter(item => item.category === this.category()));
  readonly topics = computed(() => Array.from(new Set(this.group().map(item => item.topic).filter(Boolean))).sort());
  readonly topic = signal('');
  readonly matches = computed(() => {
    const query = this.search().trim().toLowerCase().replaceAll('_', ' ');
    return this.group().filter(item => (!this.topic() || item.topic === this.topic()) &&
      [item.name, item.header, item.body, item.topic, item.useCase, ...item.industries]
        .some(text => text.toLowerCase().replaceAll('_', ' ').includes(query)))
      .sort((a, b) => Number(b.name === 'verify_otp_usecase') - Number(a.name === 'verify_otp_usecase'));
  });
  readonly selected = linkedSignal<LibraryItem | undefined>(() => this.matches()[0]);

  constructor() {
    this.load(this.locale());
  }

  load(locale: string): void {
    this.locale.set(locale);
    this.topic.set('');
    this.rows.set(null);
    void this.session.run(async () => {
      const epoch = this.session.epoch();
      const rows = await this.catalog.api.request<LibraryItem[]>('/v1/template-library?locale=' + encodeURIComponent(locale));
      if (this.session.active(epoch, !this.destroy.destroyed) && this.locale() === locale) this.rows.set(rows);
    });
  }

  human(text: string): string {
    if (text === 'verify_otp_usecase') return 'Code with purpose';
    return text.replaceAll('_', ' ').toLowerCase().replace(/^./, c => c.toUpperCase());
  }

  count(category: string): number {
    return (this.rows() ?? []).filter(row => row.category === category).length;
  }
}
