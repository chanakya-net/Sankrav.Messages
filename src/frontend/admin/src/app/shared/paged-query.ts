import { DestroyRef, inject, signal } from '@angular/core';
import { Api, Failure } from '../core/api';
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
    const filters = new URLSearchParams();
    if (form) {
      for (const [key, value] of new FormData(form)) {
        if (typeof value === 'string' && value.trim()) filters.set(key, value.trim());
      }
    }
    this.load([''], filters);
  }

  next(): void {
    const cursor = this.data()?.next;
    if (cursor) this.load([...this.cursors(), cursor]);
  }

  previous(): void {
    if (this.page() > 1) this.load(this.cursors().slice(0, -1));
  }

  reload(): void {
    this.load(this.cursors());
  }

  private load(cursors: string[], filters = this.filters): void {
    if (this.session.pending() || this.session.unavailable()) return;
    void this.session.run(async () => {
      const epoch = this.session.epoch();
      const query = new URLSearchParams(filters);
      const cursor = cursors.at(-1);
      if (cursor) query.set('cursor', cursor);
      this.data.set(null);
      try {
        const result = await this.api.request<T>(this.path() + (query.size ? '?' + query : ''));
        if (!this.session.active(epoch, !this.destroy.destroyed)) return;
        this.filters = filters;
        this.cursors.set(cursors);
        this.data.set(result);
      } catch (error) {
        if (!this.session.active(epoch, !this.destroy.destroyed)) return;
        if (cursor && error instanceof Failure && [400, 410].includes(error.status)) {
          this.cursors.set(['']);
        }
        throw error;
      }
    });
  }
}
