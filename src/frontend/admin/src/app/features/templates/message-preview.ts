import { preview } from './draft';
import type { Draft } from './models';

export function messagePreview(d: Draft) {
  const otp = d.authentication;
  const minutes = otp?.expirationMinutes;
  const expiry = minutes ? 'This code expires in ' + minutes + (minutes === 1 ? ' minute.' : ' minutes.') : '';
  return {
    footer: otp ? expiry : d.footer,
    media: ['Image', 'Attachment'].includes(d.variant),
    header: preview(d.header, d.headerFields),
    body: otp?.libraryTemplateName ? preview(d.body, otp.fixedPurpose == null ? d.bodyFields :
      [...d.bodyFields, { name: '2', type: 'Text', limit: 60, example: otp.fixedPurpose }])
      : otp ? d.bodyFields[0].example + ' is your verification code.' +
      (otp.securityRecommendation ? ' For your security, do not share this code.' : '')
      : preview(d.body, d.bodyFields),
  };
}
