import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { FormsModule } from '@angular/forms';
import type { Authentication, Draft } from '../models';
import { EditorField } from './editor-field';

@Component({
  selector: 'mb-otp',
  imports: [EditorField, FormsModule],
  templateUrl: './otp.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Otp {
  readonly draft = input.required<Draft>();
  readonly changed = output<void>();
  private sample = 'Vehicle pickup for JC-1042';
  private fixed = '';

  action(otp: Authentication, type: Authentication['otpType']): void {
    otp.otpType = type;
    otp.zeroTapTermsAccepted = false;
    if (type === 'COPY_CODE') {
      otp.supportedApps = [];
      otp.autofillText = null;
    } else if (!otp.supportedApps?.length) {
      otp.supportedApps = [{ packageName: '', signatureHash: '' }];
    }
    this.changed.emit();
  }

  addApp(otp: Authentication): void {
    otp.supportedApps?.push({ packageName: '', signatureHash: '' });
    this.changed.emit();
  }

  mode(value: string): void {
    const draft = this.draft();
    const otp = draft.authentication;
    if (!otp) return;
    if (value === 'fixed') {
      this.sample = draft.bodyFields[1].example;
      draft.bodyFields = [draft.bodyFields[0]];
      otp.fixedPurpose = this.fixed;
    } else {
      this.fixed = otp.fixedPurpose ?? '';
      otp.fixedPurpose = null;
      draft.bodyFields = [draft.bodyFields[0], { name: '2', type: 'Text', limit: 60, example: this.sample }];
    }
    this.changed.emit();
  }
}
