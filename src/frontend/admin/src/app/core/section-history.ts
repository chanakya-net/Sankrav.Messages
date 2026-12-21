import { computed, linkedSignal, type Signal } from '@angular/core';
import { sectionFromLocation, sections } from './access';

const paths = new Set<string>(sections.map(([key]) => key));

function index(): number | null {
  return typeof history.state?.mbIdx === 'number' ? history.state.mbIdx : null;
}

export class SectionHistory {
  private active = index() ?? 0;
  private restoring: number | null = null;

  constructor() {
    if (index() == null) this.remember();
  }

  private remember(): void {
    const previous = history.state && typeof history.state === 'object' ? history.state : {};
    history.replaceState({ ...previous, mbIdx: this.active }, '', location.pathname + location.search + location.hash);
  }

  restore(popped?: number | null): void {
    const delta = this.active - (popped ?? this.active - 1);
    if (delta === 0) return;
    this.restoring = this.active;
    history.go(delta);
  }

  visit(section: string, push: boolean, popped?: number | null): void {
    this.restoring = null;
    if (push && paths.has(section) && location.pathname !== '/' + section) {
      this.active++;
      history.pushState({ mbIdx: this.active }, '', '/' + section);
    } else if (!push) {
      this.active = popped ?? Math.max(0, this.active - 1);
      if (popped == null) this.remember();
    }
  }

  pop(next: string, current: string, navigate: (next: string, popped: number | null) => void): void {
    const popped = index();
    const restoring = this.restoring;
    this.restoring = null;
    if (restoring !== null && popped === restoring) return;
    if (next !== current) {
      navigate(next, popped);
      return;
    }
    this.active = popped ?? this.active + 1;
    if (popped == null) this.remember();
  }
}

// Resolve the return page before the first authenticated render, including a reset + restore
// within a single frame. Periodic status refreshes of the same session preserve local navigation.
export function workspaceNavigation(account: Signal<unknown>, generation: Signal<number>) {
  const source = computed(() => account() ? generation() : -generation());
  return {
    section: linkedSignal({ source, computation: sectionFromLocation }),
    initial: linkedSignal({ source, computation: () => '' }),
    exceptionApp: linkedSignal({ source, computation: () => '' }),
    deliveryOpen: linkedSignal({ source, computation: () => false }),
  };
}
