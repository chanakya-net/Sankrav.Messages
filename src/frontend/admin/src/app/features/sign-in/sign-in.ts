import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { BrnButton } from '@spartan-ng/brain/button';
import { SessionFacade } from '../../core/session.facade';

@Component({
  selector: 'mb-sign-in',
  imports: [BrnButton],
  templateUrl: './sign-in.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class SignIn {
  readonly session = inject(SessionFacade);
}
