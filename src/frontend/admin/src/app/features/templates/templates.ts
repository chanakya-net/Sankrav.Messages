import { BrnButton } from '@spartan-ng/brain/button';
import { NgTemplateOutlet } from '@angular/common';
import {
  afterRenderEffect, ChangeDetectionStrategy, Component, computed, inject, input, output, signal, viewChild, viewChildren,
  type ElementRef, type TemplateRef
} from '@angular/core';
import { LucideBookOpen, LucideListFilter, LucidePlus, LucideDownload, LucideSearch, LucideSend } from '@lucide/angular';
import { Library } from './library';
import { Editor } from './editor/editor';
import { variants, type Provider } from './models';
import { CatalogFacade } from './store/catalog.facade';
import { CatalogStore } from './store/catalog.store';
import { canTest } from '../../core/access';
import { time } from '../../shared/time';

@Component({
  selector: 'mb-templates',
  providers: [CatalogStore, CatalogFacade],
  imports: [NgTemplateOutlet, Library, BrnButton, LucideBookOpen, LucideListFilter, LucidePlus,
    LucideSearch, LucideDownload, LucideSend, Editor],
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
  readonly testRevision = output<string>();
  readonly canTest = canTest;
  readonly publishedApps = Object.keys;
  readonly feedback = input.required<TemplateRef<unknown>>();
  readonly wizard = viewChild<ElementRef<HTMLDialogElement>>('wizard');
  readonly statuses = ['', 'Approved', 'Pending', 'Draft', 'Rejected'];
  readonly expanded = signal(false);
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
    afterRenderEffect(() => {
      const modal = this.wizard()?.nativeElement;
      if (!modal) return;
      if (this.session.unavailable()) modal.close();
      else if (!modal.open) modal.showModal();
      if (this.session.error()) modal.querySelector<HTMLElement>('[role="alert"]')?.focus();
    });
    this.catalog.restore();
  }

  reload(): void {
    const editor = this.editor();
    if (editor) void editor.leave(() => this.catalog.restore());
    else this.catalog.restore();
  }

  dismiss(event: Event): void {
    event.preventDefault();
    if (!this.session.pending()) this.editor()?.back();
  }

  apply(form: HTMLFormElement, status?: string): void {
    const values = Object.fromEntries(Array.from(new FormData(form), ([key, value]) => [key, String(value)]));
    if (status !== undefined) values['status'] = status;
    this.catalog.list(values, true);
  }

  page(delta: number): void {
    const cursor = this.state.offset() + delta;
    this.catalog.list({ cursor: cursor ? String(cursor) : '' });
  }

  active(products: Record<string, number>): string {
    return Object.entries(products).map(([name, version]) => name + ' v' + version).join(', ') || 'Unpublished';
  }

  mappingIssue(item: Provider): string {
    if (item.category === 'AUTHENTICATION') return item.authentication ? '' : 'Unsupported OTP format';
    for (const part of item.components) {
      if (part.type === 'CAROUSEL') return 'Carousels are not supported';
    }
    for (const part of item.components) {
      if (!['HEADER', 'BODY', 'FOOTER', 'BUTTONS'].includes(part.type)) return 'Unsupported component';
      if (part.type === 'HEADER' && !['TEXT', 'DOCUMENT', 'IMAGE'].includes(part.format ?? '')) return 'Unsupported header';
      for (const button of part.buttons ?? []) {
        if (button.type === 'URL' && !button.url) return 'Fixed links are not supported';
        if (!['URL', 'QUICK_REPLY'].includes(button.type)) return 'Unsupported button';
      }
    }
    return '';
  }
}
