import { ChangeDetectionStrategy, Component, computed, DestroyRef, inject, input, signal, type OnInit } from '@angular/core';
import { messagePreview } from './message-preview';
import { otpAction, type Catalog, type Detail, type EditorData, type Impact } from './models';
import { base, CatalogFacade } from './store/catalog.facade';
import { CatalogStore } from './store/catalog.store';
import { TestMessage } from './test-message';

type Row = Catalog['rows'][number];
type Selection = 'greeting' | { id: string; saved: NonNullable<EditorData['saved']> };

@Component({
  selector: 'mb-test-send',
  templateUrl: './test-send.html',
  providers: [CatalogStore, CatalogFacade],
  imports: [TestMessage],
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TestSend implements OnInit {
  readonly initial = input('');
  private readonly catalog = inject(CatalogFacade);
  private readonly destroy = inject(DestroyRef);
  readonly session = this.catalog.session;
  readonly rows = signal<Row[]>([]);
  readonly more = signal(false);
  readonly selected = signal<Selection | null>('greeting');
  readonly otpAction = otpAction;
  readonly saved = computed(() => {
    const choice = this.selected();
    return choice && choice !== 'greeting' ? choice.saved : undefined;
  });
  readonly preview = computed(() => {
    const draft = this.saved()?.revision.draft;
    return draft ? { ...messagePreview(draft), draft } : null;
  });

  ngOnInit(): void {
    if (this.initial()) this.selected.set(null);
    this.load(0, this.initial());
  }

  reload(): void {
    this.selected.set(null);
    this.load();
  }

  load(offset = 0, initial = ''): void {
    void this.session.run(async () => {
      const epoch = this.session.epoch();
      const page = await this.catalog.api.request<Catalog>('/v1/templates?application=metatest&cursor=' + offset);
      if (!this.session.active(epoch, !this.destroy.destroyed)) return;
      const rows = page.rows.filter(row => row.active['metatest']);
      this.rows.set(offset ? [...this.rows(), ...rows] : rows);
      this.more.set(page.more);
      if (initial) await this.inspect(initial);
    });
  }

  choose(id: string): void {
    if (this.session.pending()) return;
    this.session.clear();
    this.selected.set(id === 'greeting' ? 'greeting' : null);
    if (id && id !== 'greeting') void this.session.run(() => this.inspect(id));
  }

  private async inspect(id: string): Promise<void> {
    const epoch = this.session.epoch();
    // The latest revision can differ from the one granted to MetaTest.
    const impact = await this.catalog.api.request<Impact>(base(id) + '/impact');
    if (!this.session.active(epoch, !this.destroy.destroyed)) return;
    const grant = impact.rows.find(item => item.applicationId === 'metatest' && item.enabled !== false)?.grant;
    if (!grant?.current) throw new Error('Publication changed. Reload the templates and choose again.');
    const detail = await this.catalog.api.request<Detail>(base(grant.current));
    if (!this.session.active(epoch, !this.destroy.destroyed)) return;
    this.selected.set({ id, saved: { ...detail, impact, revisions: [] } });
  }
}
