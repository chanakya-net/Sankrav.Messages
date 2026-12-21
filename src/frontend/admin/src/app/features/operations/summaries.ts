import { ChangeDetectionStrategy, Component, input, type OnInit } from '@angular/core';
import { PagedQuery } from '../../shared/paged-query';
import { time } from '../../shared/time';

interface Counts {
  requested: number;
  sent: number;
  delivered: number;
  read: number;
  failed: number;
  blocked: number;
}

interface Summary {
  next: string | null;
  asOf: string;
  stale: boolean;
  from?: string;
  to?: string;
  zone: string;
  rows: (Partial<Counts> & {
    application: string;
    enabled?: boolean;
    key?: string;
    locale?: string;
    variant?: string;
    template?: string;
    number?: number;
    status?: string;
    day?: string;
    category?: string;
    count?: number;
  })[];
}

@Component({
  selector: 'mb-summaries',
  templateUrl: './summaries.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Summaries implements OnInit {
  readonly area = input.required<string>();
  readonly title = input.required<string>();
  readonly list = new PagedQuery<Summary>(() => '/v1/summaries/' + this.area());
  readonly session = this.list.session;
  readonly counts = ['requested', 'sent', 'delivered', 'read', 'failed', 'blocked'] as const;
  readonly statuses = ['Accepted', 'Blocked', 'Deferred', 'Delivered', 'Expired', 'Failed', 'Pending', 'Queued', 'Read', 'Sent',
    'Submitting', 'Suppressed', 'Unknown'];
  readonly time = time;

  ngOnInit(): void {
    this.reload();
  }

  reload(): void {
    this.list.reload();
  }
}
