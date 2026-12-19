import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { FormsModule } from '@angular/forms';
import type { Button } from '../models';

@Component({
  selector: 'mb-buttons',
  imports: [FormsModule],
  templateUrl: './buttons.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Buttons {
  readonly buttons = input.required<Button[]>();
  readonly changed = output<void>();

  add(): void {
    const buttons = this.buttons();
    buttons.push({ index: buttons.length, type: 'URL', label: '', prefix: '', example: '', limit: 128 });
    this.changed.emit();
  }

  remove(index: number): void {
    const buttons = this.buttons();
    buttons.splice(index, 1);
    for (const [i, button] of buttons.entries()) button.index = i;
    this.changed.emit();
  }
}
