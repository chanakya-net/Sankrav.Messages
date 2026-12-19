import { TestMessage } from './test-message';
import { JsonPipe } from '@angular/common';
import {
  afterRenderEffect, ChangeDetectionStrategy, Component, computed, inject, viewChild, viewChildren, type ElementRef
} from '@angular/core';
import { LucideDownload, LucideSearch } from '@lucide/angular';
import { Editor } from './editor/editor';
import { variants } from './models';
import { CatalogFacade } from './store/catalog.facade';
import { CatalogStore } from './store/catalog.store';
import { time } from '../../shared/time';

@Component({
  selector: 'mb-templates',
  providers: [CatalogStore, CatalogFacade],
  imports: [TestMessage, JsonPipe, LucideSearch, LucideDownload, Editor],
  templateUrl: './templates.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Templates {
  readonly catalog = inject(CatalogFacade);
  readonly state = this.catalog.state;
  readonly session = this.catalog.session;
  readonly editor = viewChild(Editor);
  readonly links = viewChildren<ElementRef<HTMLButtonElement>>('link');
  readonly time = time;
  readonly hasFilters = computed(() => {
    const page = this.state.page();
    return page.kind === 'list' && Object.keys(page.query).length > 0;
  });
  readonly filters = computed(() => {
    const page = this.state.page();
    return [
      { key: 'application', values: page.kind === 'list' ? page.catalog.apps : [] },
      { key: 'locale', values: this.session.account()?.locales ?? [] },
      { key: 'variant', values: variants },
      { key: 'status', values: ['Draft', 'Submitting', 'Pending', 'Approved', 'Rejected', 'Paused',
        'Disabled', 'Reclassified', 'Incompatible', 'Retired'] },
      { key: 'publication', values: ['Published', 'Unpublished'] },
    ];
  });

  constructor() {
    afterRenderEffect(() => {
      const id = this.state.lastRow();
      this.links().find(link => link.nativeElement.dataset['id'] === id)?.nativeElement.focus();
    });
    this.catalog.restore();
  }

  reload(): void {
    const editor = this.editor();
    if (editor) void editor.leave(() => this.catalog.restore());
    else this.catalog.restore();
  }

  apply(form: HTMLFormElement): void {
    const values = Object.fromEntries(Array.from(new FormData(form), ([key, value]) => [key, String(value)]));
    this.catalog.list(values, true);
  }

  page(delta: number): void {
    const cursor = this.state.offset() + delta;
    this.catalog.list({ cursor: cursor ? String(cursor) : '' });
  }

  active(products: Record<string, number>): string {
    return Object.entries(products).map(([name, version]) => name + ' v' + version).join(', ') || 'Unpublished';
  }
}
