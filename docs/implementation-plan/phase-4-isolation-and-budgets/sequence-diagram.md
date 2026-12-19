# Phase 4 — Sequence diagrams

[Phase 4 runbook](../../phase-4.md) · [Specification](specification.md) · [High-level design](high-level-design.md) · Sequence diagrams · [Implementation plan](implementation-plan.md) · [Acceptance criteria](acceptance-criteria.md)

Each diagram follows one decision. Database arrows describe logical operations. A committed status event is published asynchronously. All provider calls in verification use a recording stub. See the [design](high-level-design.md) for constraints and lock order.

## 1. Trusted intake and duplicate delivery

```mermaid
sequenceDiagram
    participant P as Product outbox
    participant B as Broker
    participant W as Ingress worker
    participant D as PostgreSQL
    participant S as Status publisher
    P->>B: Publish protected command with original route
    alt Principal cannot write this exchange
        B-->>P: Refuse publication
    else Bound application endpoint
        B->>W: Deliver command to configured endpoint
        W->>W: Verify route, envelope, scope and merchant
        alt Unknown owner or forged application
            W->>D: Quarantine safely without victim status
        else Verified ownership
            W->>D: Claim scoped key and compare canonical digest
            alt New request
                D->>D: Pin revision, deadline and protected work
                D->>D: Commit dispatch and queued status
            else Same content
                D-->>W: Return existing dispatch and projection
            else Different content
                D->>D: Audit conflict without changing winner
            end
        end
        W-->>B: Acknowledge only after durable handling
        opt New committed status
            S->>D: Lease event with bound application
            S->>B: Publish to product status exchange
            B-->>P: Deliver scoped event and version
        end
    end
```

A worker crash after commit and before acknowledgement causes another lookup of the same dispatch. It cannot grant a second submission. A lost status acknowledgement may repeat an event ID.

## 2. Signed opt-out and a delayed grant

```mermaid
sequenceDiagram
    participant C as Customer
    participant H as Webhook
    participant D as PostgreSQL
    participant P as Product
    participant W as Retry worker
    C->>H: Localized stop phrase or opt-out button via provider
    H->>H: Verify signature, account and sender
    alt Invalid signature or wrong asset
        H-->>H: Reject or isolate without changing consent
    else Ambiguous intent
        H->>D: Store restricted support reference
    else Explicit stop
        H->>D: Deduplicate inbound ID and lock recipient
        D->>D: Commit inbox and stop generation together
        D-->>H: Durable stop permits acknowledgement
        P->>D: Authenticated older grant through control consumer
        D-->>P: Preserve withdrawal and record stale event
        W->>D: Check latest generation and pinned consent
        D-->>W: Suppress retry across affected products
        P->>D: Fresh Garage grant acknowledging stop via consumer
        D->>D: Enable only the renewed appointment scope
        W->>D: Check Retail invoice permission
        D-->>W: Retail remains suppressed
    end
```

The product arrows represent authenticated control messages handled by the service. Products have no direct database access. An inbox write failure must leave the stop retryable. No dashboard call is involved.

## 3. Payment, rescheduling and out-of-order reminders

```mermaid
sequenceDiagram
    participant P as Product
    participant I as Control consumer
    participant D as PostgreSQL
    participant W as Worker
    participant M as Provider
    alt Cancellation arrives before the send
        P->>I: Cancel reminder occurrence after payment
        I->>D: Commit scoped tombstone and event ID
        P->>W: Delayed reminder via trusted ingress
        W->>D: Check transaction guard and occurrence
        D-->>W: Cancelled without attempt
    else Cancellation arrives while media is prepared
        W->>W: Finish preparation outside database locks
        P->>I: Supersede old appointment revision
        I->>D: Commit through-revision marker
        W->>D: Lock transaction guard and recheck
        D-->>W: Deny old revision and schedule media cleanup
        Note over P,W: Replacement occurrence needs independent authorization
    else Submission may already have started
        W->>D: Commit covered attempt
        W->>M: Begin POST
        P->>I: Cancel the submitted occurrence
        I->>D: Record late race and block future attempts
        M-->>W: Return acceptance if available
        W->>D: Preserve evidence and open hold
    end
```

A transaction cancellation has a narrower effect than a customer withdrawal. Cancelling a reminder must leave an independently authorized receipt eligible.

## 4. Fair selection and media preflight

```mermaid
sequenceDiagram
    participant R as Replica A
    participant G as Replica B
    participant D as Scheduler and policy store
    participant F as Private files
    participant M as Provider media endpoint
    R->>D: Lease next due Retail item and advance turn
    G->>D: Lease next eligible Garage item
    R->>D: Check policy, four limits, quote and balance
    alt Retail recipient at capacity
        D-->>R: Defer until latest blocking reset
    else Retail permission or funding denied
        D-->>R: Record scoped block before upload
    else Retail attachment eligible
        R->>F: Resolve immutable tenant-owned file
        F-->>R: Validated content
        R->>M: Upload media outside transaction
        M-->>R: Media reference
        R->>D: Store preparation and enter final selection
    end
    G->>D: Request ready turn independently
    D-->>G: Authorize final checks when capacity permits
```

Preflight consumes no permits and creates no financial hold. A media upload can succeed even if the subsequent message is denied. A broken file ends the path before upload. A limiter outage defers work without using a provider retry.

## 5. Final authorization and the last available amount

```mermaid
sequenceDiagram
    participant A as Worker A
    participant B as Worker B
    participant D as PostgreSQL
    participant M as Message endpoint
    Note over A,B: Distinct Retail dispatches each require INR 0.115
    Note over D: Exactly INR 0.115 remains and permits are available
    A->>D: Lock dispatch, policy guards, permits and period
    B->>D: Request overlapping locks for second dispatch
    D->>D: Recheck time, permission, cancellation and price
    D->>D: Increase held only if covered
    D->>D: Commit permits, quote, ledger, hold and Submitting
    D-->>A: Confirm new attempt ownership
    D->>D: Recheck B against committed balance
    D->>D: Commit BudgetExceeded with no permit or hold for B
    D-->>B: Return scoped rejection
    A->>M: POST once outside transaction
    alt Accepted with provider ID
        A->>D: Bind receipt and keep hold
    else Definite pre-acceptance rejection
        A->>D: Release once and evaluate retry policy
    else Lost response or uncertain transmission
        A->>D: Retain coverage and request reconciliation
    end
```

When the database aborts the transaction, all tentative writes roll back. When the commit response is lost, reload the attempt before recovery. Never send on an unconfirmed commit. A retry, if permitted, starts again at eligibility checks.

## 6. Delivery evidence before the response or after a failure

```mermaid
sequenceDiagram
    participant H as Signed webhook
    participant D as PostgreSQL
    participant P as Projection worker
    participant W as Submission worker
    participant S as Status relay
    H->>D: Persist verified evidence and inbound identity
    P->>D: Lock related dispatches and resolve sender binding
    alt Missing or conflicting binding
        P->>D: Preserve facts for repair without moving money
    else Accepted then failed with code 131026
        P->>D: Preserve failure and unresolved hold
        H->>D: Persist later verified delivery
        P->>D: Re-evaluate all facts with conflict visible
    end
    opt Resolved attempt with delivery evidence
        P->>D: Lock original period and open reservation
        alt Verified billable amount
            D->>D: Remove hold and add spend once
        else Confirmed free
            D->>D: Release once with no debit
        else Billing unclear
            D->>D: Retain pending amount for review
        end
        D->>D: Commit projection, accounting and status event
        W->>D: Merge late HTTP receipt without downgrade
        S->>D: Read committed event
        H->>D: Persist later read or duplicate callback
        P->>D: Update evidence without repeated settlement
    end
```

A read that first establishes delivery uses the same billing decision. A later clarification of pending pricing closes the outstanding amount once. A correction after closure uses a separate linked entry.

## 7. Preview, concurrent edits and explicit retry

```mermaid
sequenceDiagram
    participant O as Operator
    participant A as Private Admin API
    participant D as PostgreSQL
    participant W as Worker
    O->>A: Read Retail budget and preview a new cap
    A->>D: Read authoritative balances at version 41
    A-->>O: Project available amount without mutation
    W->>D: Reserve a competing attempt and advance version
    O->>A: Commit change against version 41
    A->>D: Check actor, operation receipt and locked version
    D-->>A: Version conflict
    A-->>O: Refresh balance and preview again
    O->>A: Submit updated edit with new operation ID
    A->>D: Validate commitment floor and renewal scope
    D->>D: Commit change, receipt, audit and crossing events
    D-->>A: Return authoritative new balance
    O->>A: Repeat identical operation after lost response
    A->>D: Read stored operation receipt
    A-->>O: Return same outcome without new credit
    Note over D,W: Rejected work stays blocked after funding
    O->>A: Explicitly review a still-valid blocked request
    A->>W: Queue authorized re-evaluation through durable work
    W->>D: Repeat all policy and financial checks
```

## 8. Rollover, late charge and freeze

```mermaid
sequenceDiagram
    participant W as Worker
    participant D as PostgreSQL
    participant E as Evidence processor
    participant J as Nightly verification
    participant O as Finance operator
    W->>D: Commit January attempt and hold
    D->>D: Open February under account lock at local midnight
    E->>D: Settle January hold using pinned quote
    E->>D: Append verified late January charge above coverage
    D->>D: Freeze account across periods and stage alert
    W->>D: Request new February authorization
    D-->>W: Deny frozen application despite new funds
    J->>D: Compare ledger, balances and open holds at same cutoff
    alt Unexplained divergence
        J->>D: Preserve freeze and record discrepancy
    else Verified correction and resolved deficit
        O->>D: Submit documented repair through management API
        J->>D: Verify clean rebuild and evidence links
        O->>D: Explicitly clear resolved freeze through management API
    end
    Note over W,D: Other applications continue under their own accounts
```

## 9. Crash recovery and redelivery

```mermaid
sequenceDiagram
    participant B as Durable work queue
    participant W as Original worker
    participant D as PostgreSQL
    participant R as Recovery worker
    B->>W: Deliver work under lease
    W->>D: Begin final authorization
    alt Failure before commit
        D->>D: Roll back permits and reservation
        B->>R: Redeliver after recovery
        R->>D: Acquire new lease and revalidate
    else Commit succeeded but worker disappeared
        D->>D: Preserve Submitting and original hold
        B->>R: Redeliver after lease expiry
        R->>D: Find committed attempt by scoped identity
        D-->>R: Do not resubmit or release on lease expiry
        R->>D: Record unresolved review and await evidence
    else Settlement committed before status publication
        R->>D: Lease outstanding status event
        R->>B: Publish original event ID and projection version
        R->>D: Confirm publication by row and lease
    end
```

The absence of a recorded response cannot distinguish a crash before transmission from a crash after provider acceptance. Only conclusive evidence can resolve that uncertainty.
