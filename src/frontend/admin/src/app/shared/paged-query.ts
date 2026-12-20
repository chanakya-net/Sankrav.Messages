import { DestroyRef, inject, signal } from '@angular/core';
import { Api } from '../core/api';
import { SessionStore } from '../core/session.store';

export class PagedQuery<T extends { next: string | null }> {
  readonly data = signal<T | null>(null);
  readonly session = inject(SessionStore);
  private readonly api = inject(Api);
  private readonly destroy = inject(DestroyRef);
  private readonly cursors = signal<string[]>(['']);
  private filters = new URLSearchParams();

  constructor(private readonly path: () => string) {}

  page(): number {
    return this.cursors().length;
  }

  search(form?: HTMLFormElement): void {
    this.filters = new URLSearchParams();
    if (form) {
      for (const [key, value] of new FormData(form)) {
        if (typeof value === 'string' && value.trim()) this.filters.set(key, value.trim());
      }
    }
    this.cursors.set(['']);
    this.reload();
  }

  next(): void {
    const cursor = this.data()?.next;
    if (!cursor) return;
    this.cursors.update(previous => [...previous, cursor]);
    this.reload();
  }

  previous(): void {
    if (this.page() <= 1) return;
    this.cursors.update(previous => previous.slice(0, -1));
    this.reload();
  }

  reload(): void {
    void this.session.run(async () => {
      const epoch = this.session.epoch();
      const query = new URLSearchParams(this.filters);
      const cursor = this.cursors().at(-1);
      if (cursor) query.set('cursor', cursor);
      this.data.set(null);
      const result = await this.api.request<T>(this.path() + (query.size ? '?' + query : ''));
      if (this.session.active(epoch, !this.destroy.destroyed)) this.data.set(result);
    });
  }
}
