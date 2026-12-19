import { signal } from '@angular/core';

export class CreationSteps {
  readonly titles = ['Template details', 'Message', 'Buttons and applications', 'Review template'];
  readonly current = signal(0);

  move(offset: number, heading: HTMLElement): void {
    this.current.update(index => index + offset);
    requestAnimationFrame(() => {
      heading.focus({ preventScroll: true });
      heading.scrollIntoView({ block: 'nearest' });
    });
  }

  reveal(control: HTMLElement): void {
    const step = control.closest<HTMLElement>('[data-step]');
    if (step) this.current.set(Number(step.dataset['step']));
    requestAnimationFrame(() => control.focus());
  }
}
