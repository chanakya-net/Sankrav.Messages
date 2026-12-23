import { ChangeDetectionStrategy, Component, DestroyRef, inject, input, linkedSignal } from '@angular/core';
import { time } from '../../../shared/time';
import type { Entry, Revision } from '../models';
import { base, CatalogFacade } from '../store/catalog.facade';

@Component({
  selector: 'mb-revision-history',
  templateUrl: './revision-history.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RevisionHistory {
  readonly revision = input.required<Revision>();
  private readonly catalog = inject(CatalogFacade);
  private readonly destroy = inject(DestroyRef);
  readonly session = this.catalog.session;
  readonly time = time;
  readonly entries = linkedSignal<Revision, Entry[] | null>({ source: this.revision, computation: () => null });

  show(): void {
    const revision = this.revision();
    const epoch = this.session.epoch();
    this.entries.set(null);
    void this.session.run(async () => {
      const entries = await this.catalog.api.request<Entry[]>(base(revision.id) + '/history');
      if (this.session.active(epoch, !this.destroy.destroyed) && revision === this.revision()) this.entries.set(entries);
    });
  }
}
