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

export interface Draft {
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
  provider?: Provider;
  saved?: Detail & { revisions: Summary[]; impact: Impact; history: Entry[] };
}

export const variants = ['Text', 'Attachment', 'Image', 'SecureLink'];
