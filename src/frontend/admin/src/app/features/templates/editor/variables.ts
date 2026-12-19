import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { FormsModule } from '@angular/forms';
import type { Field } from '../models';

@Component({
  selector: 'mb-variables',
  imports: [FormsModule],
  templateUrl: './variables.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Variables {
  readonly fields = input.required<Field[]>();
  readonly changed = output<void>();
}
