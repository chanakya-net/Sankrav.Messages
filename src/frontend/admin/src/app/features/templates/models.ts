export interface Field {
  name: string;
  type: string;
  limit: number;
  example: string;
}

export interface Button {
  index: number;
  type: string;
  label: string;
  prefix: string;
  example: string;
  limit: number;
}

export type Category = 'UTILITY' | 'MARKETING' | 'AUTHENTICATION';

export interface Authentication {
  libraryTemplateName?: string | null;
  fixedPurpose?: string | null;
  copyButtonText?: string | null;
  otpType?: 'COPY_CODE' | 'ONE_TAP' | 'ZERO_TAP';
  supportedApps?: { packageName: string; signatureHash: string }[];
  autofillText?: string | null;
  zeroTapTermsAccepted?: boolean;
  deliverySeconds?: number | null;
  securityRecommendation: boolean;
  expirationMinutes: number | null;
}

export function otpAction(otp: Authentication): string {
  if (otp.otpType === 'ZERO_TAP') return 'Zero-tap autofill';
  if (otp.otpType === 'ONE_TAP') return otp.autofillText?.trim() || 'Autofill';
  return otp.copyButtonText?.trim() || 'Copy code';
}

export interface LibraryItem {
  name: string;
  category: 'AUTHENTICATION' | 'UTILITY';
  topic: string;
  useCase: string;
  industries: string[];
  header: string;
  body: string;
  footer: string;
  buttons: { type: string; label: string }[];
  draft: Draft | null;
}

export interface Draft {
  libraryProof?: string | null;
  category: Category;
  authentication?: Authentication | null;
  key: string;
  name: string;
  purpose: string;
  locale: string;
  variant: string;
  header: string;
  body: string;
  footer: string;
  named: boolean;
  headerFields: Field[];
  bodyFields: Field[];
  buttons: Button[];
  proposed: string[];
}

export interface Provider {
  category?: Category;
  authentication?: Authentication | null;
  id: string;
  language: string;
  name: string;
  format: string;
  components: {
    type: string;
    text: string | null;
    format: string | null;
    buttons: { type: string; text: string; url: string | null }[] | null;
  }[];
}

export interface Summary {
  id: string;
  number: number;
  locale: string;
  variant: string;
  status: string;
  stop: string | null;
}

export interface Revision extends Summary {
  key: string;
  draft: Draft;
  version: number;
  category?: string;
  eligible?: boolean;
  canSync?: boolean;
  reason: string | null;
  observed: string | null;
  nextSync: string | null;
  providerName?: string;
  providerId?: string | null;
  sampleType: string | null;
}

export interface Operation {
  id: string;
  kind: string;
  created: string;
  state: string;
  error: string | null;
  due: string;
}

export interface Grant {
  version: number;
  current: string | null;
  scheduled: string | null;
  effective: string | null;
  scheduleStatus: string | null;
}

export interface Product {
  applicationId: string;
  enabled?: boolean;
  current: number | null;
  eligible?: boolean;
  waiting?: number;
  grant?: Grant | null;
  previous?: Draft | null;
}

export interface Impact {
  asOf: string;
  rows: Product[];
  usage?: { applicationId: string; state: string; count: number }[];
}

export interface Entry {
  action: string;
  actor: string;
  at: string;
  applicationId?: string;
  reason?: string;
  before?: string;
  after?: string;
  version: number | null;
}

export interface Issue {
  field: string;
  message: string;
}

export interface Detail {
  advice?: string | null;
  revision: Revision;
  issues: Issue[];
  operation: Operation | null;
}

export interface Catalog {
  apps: string[];
  more: boolean;
  rows: {
    id: string;
    name: string;
    key: string;
    locale: string;
    variant: string;
    category: Category;
    number: number;
    state: string;
    active: Record<string, number>;
    observed: string | null;
    stale: boolean;
  }[];
}

export interface EditorData {
  draft: Draft;
  apps: string[];
  copy?: boolean;
  library?: string;
  provider?: Provider;
  // accessNotice describes the access change that caused this reload.
  saved?: Detail & { revisions: Summary[]; impact: Impact; accessNotice?: string };
}

export const variants = ['Text', 'Attachment', 'Image', 'SecureLink'];
