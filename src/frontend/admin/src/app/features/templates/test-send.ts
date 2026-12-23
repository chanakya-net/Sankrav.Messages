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
  readonly applications = signal<string[]>(['metatest']);
  readonly application = signal('metatest');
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
    this.start();
  }

  private start(): void {
    const id = this.initial();
    if (!id) return this.load();
    this.selected.set(null);
    this.application.set('');
    this.applications.set([]);
    void this.session.run(async () => {
      const epoch = this.session.epoch();
      const impact = await this.catalog.api.request<Impact>(base(id) + '/impact');
      if (!this.session.active(epoch, !this.destroy.destroyed)) return;
      const apps = impact.rows.filter(row => row.enabled !== false && row.grant?.current).map(row => row.applicationId);
      this.applications.set(apps);
      if (!apps.length) throw new Error('This template has no active grant for an enabled application.');
      if (apps.length === 1) {
        this.application.set(apps[0]);
        await this.loadPage(0);
        if (this.session.active(epoch, !this.destroy.destroyed)) await this.inspect(id, impact);
      }
    });
  }

  selectApplication(app: string): void {
    const initial = !this.application() ? this.initial() : '';
    this.application.set(app);
    this.selected.set(null);
    this.rows.set([]);
    this.load(0, initial);
  }

  reload(): void {
    if (!this.application()) return this.start();
    this.selected.set(null);
    this.rows.set([]);
    this.load();
  }

  load(offset = 0, initial = ''): void {
    void this.session.run(async () => {
      const epoch = this.session.epoch();
      await this.loadPage(offset);
      if (initial && this.session.active(epoch, !this.destroy.destroyed)) await this.inspect(initial);
    });
  }

  private async loadPage(offset: number): Promise<void> {
    const epoch = this.session.epoch();
    const path = '/v1/templates?application=' + encodeURIComponent(this.application());
    const page = await this.catalog.api.request<Catalog>(path + '&cursor=' + offset);
    if (!this.session.active(epoch, !this.destroy.destroyed)) return;
    this.applications.set([...new Set(['metatest', ...page.apps])]);
    const rows = page.rows.filter(row => row.active[this.application()]);
    this.rows.set(offset ? [...this.rows(), ...rows] : rows);
    this.more.set(page.more);
  }

  choose(id: string): void {
    if (this.session.pending()) return;
    this.session.clear();
    this.selected.set(id === 'greeting' ? 'greeting' : null);
    if (id && id !== 'greeting') void this.session.run(() => this.inspect(id));
  }

  private async inspect(id: string, knownImpact?: Impact): Promise<void> {
    const epoch = this.session.epoch();
    // The latest revision can differ from the one granted to this application.
    const impact = knownImpact ?? await this.catalog.api.request<Impact>(base(id) + '/impact');
    if (!this.session.active(epoch, !this.destroy.destroyed)) return;
    const grant = impact.rows.find(item => item.applicationId === this.application() && item.enabled !== false)?.grant;
    if (!grant?.current) throw new Error('Publication changed. Reload the templates and choose again.');
    const detail = await this.catalog.api.request<Detail>(base(grant.current));
    if (!this.session.active(epoch, !this.destroy.destroyed)) return;
    this.selected.set({ id, saved: { ...detail, impact, revisions: [] } });
  }
}
