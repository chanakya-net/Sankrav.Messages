# Operator access verification

## Shared invitation release

The current release uses Identity SDK `1.1.0-preview.6` and the central invitation service. In a fresh
Docker simulation with a real Identity host and worker, API, PostgreSQL and Mailpit, a new recipient
received a single invitation with a fixed destination and eight-digit code. The browser rejected
a deliberately incorrect code and created the account with the original code. It displayed inline
TOTP enrollment, recovery codes and first-use account confirmation. Identity requested neither
a second password nor another TOTP. The recipient reached Templates with no registration verification
email and no Admin approval. Restricted API denials, disable and restore passed. The separate
ordinary numeric signup and password login test passed. Use [the browser test instructions](testing.md).

All previous development invitations are retired during this upgrade. Use fresh invitations.
The evidence below describes preceding releases and does not prescribe the current onboarding flow.

## Historical baseline

20 December 2026. Messaging base `8d09a1b`, .NET 11.0.101, Sankrav Identity `29ddce6`, pinned SDK
1.1.0-preview.4 (all three feed hashes verified). Local simulation only. Production promotion remains
subject to [federation gates](federation-evidence.md) and [role cutover](operator-roles.md).

## Email invitation follow-up

A fresh isolated simulation exercised the emailed-link flow with a separate approved Admin and
two new recipients. Both invitation messages and both Identity verification messages reached
the test Mailpit inbox. One recipient enrolled an authenticator before signing in. The other
attempted sign-in without an authenticator, returned to the invitation, enrolled, and retried from
the same tab. Both reached Templates. PostgreSQL showed two accepted invitations, no retained mail
payloads and only the Admin enrollment. Restricted routes, disable and restore passed in both runs.
That release retained the original manual link format. The current release removes it.

Transport tests used a local test relay for STARTTLS, authentication, refusal and redaction. No
external mail was sent. The original acceptance matrix below records the preceding operator
access verification. See [the test instructions](testing.md) to repeat the new journeys.

## Evidence boundaries

- **Browser** means Chromium with real local Sankrav Identity Host, Worker, PostgreSQL, MFA, pinned
  public keys, the Messaging Admin API and Angular. The standard issuer and callback names used
  isolated loopback port mappings. Four synthetic users enrolled through the account portal.
  Only the first received independent Admin approval. Three joined through dashboard invitations,
  including one who took the registration detour during sign-in.
  Blue used the local empty simulated WABA on `oa-messaging-admin-1` and `oa-operator-replica`.
  Green used a separate synthetic WABA on `oa-green`. Each had ten seeded template revisions.
  Browser sizes included 1440×900 and 390×844. Sanitized local captures are in
  `artifacts/operator-access/identity/`. Use [the test instructions](testing.md) to repeat the core journey.
- **HTTP** means TestServer with the pinned adapter, synthetic Identity clients and EF in memory.
  **UI** means desktop and mobile Playwright with fixture responses. **DB** means disposable PostgreSQL
  with separate connections and synthetic Identity evidence. Authorization race tests use a fixed
  20 December 2026 00:00 UTC clock. Real browser flows use the system clock.
- Each row describes checks that passed at the indicated level. A fixture check provides no hosted or
  real provider evidence. No Meta writes, real sends, production data, public rollout or hosted CI here.

| Case | Evidence and result |
|---|---|
| AC01 | Browser and HTTP. Scoped people and invitation lists, two session-bound pages and invalid cursor rejection. |
| AC02 | Browser and HTTP. Creation returned 201. Replays and listings never returned reusable credentials. |
| AC03 | HTTP and DB. Alias and reason validation, historical aliases, simultaneous reservation and one conflict. |
| AC04 | HTTP. Unexpected fields including role rejected before creation. |
| AC05 | Browser, UI and HTTP. Five misses alternating replicas returned 400 and the next valid pair returned 429. Fixed clock tests verified the 15-minute reset. |
| AC06 | Browser. One accepted invitation, one manager, both technical receipts and zero manager enrollment rows. |
| AC07 | Browser. Started Join, followed Create Account from Identity, verified email through the local sink, enrolled TOTP, then reopened the same link and reached Templates. UI and HTTP cover cancellation and incomplete authentication. |
| AC08 | Browser. Fresh independent manager sign-in on the second replica after restore. Simulated expiry and contact changes tested separately. |
| AC09 | Browser. Replaced credentials, mixed code and revoked pair rejected. Fixed clock tests cover exact expiry. |
| AC10 | DB. Competing account completions produced one manager and one session. Both replays failed. |
| AC11 | DB and HTTP. CLI approval and acceptance excluded one another. Existing bindings and prior denials prevented claims. |
| AC12 | DB. Issuer disable and enable permanently canceled pending admission. An accepted manager retained access. |
| AC13 | Browser. Unknown Admin received a request and required independent approval followed by receipts. |
| AC14 | Browser. Unchanged openid client. Only ordinary federation and link signals. No provider role provisioning. |
| AC15 | Browser. Green rejected Blue cookie and credentials. HTTP and service tests checked evidence, scope and attempt correlation. |
| AC16 | HTTP and DB. Delayed receipts, provisioning recovery, replay fencing and disabled-during-link cases. |
| AC17 | HTTP and service tests. Offline status, stale revisions, security floors and stream gaps fail closed. |
| AC18 | Browser cross-tab logout. Signed central denials and device/account logout tested with fixtures. |
| AC19 | Browser and UI. Activity, history and stale replies tested. Expiry tested against synthetic timestamps. |
| AC20 | HTTP. Status outage, freshness boundaries, online writes and proof checks. |
| AC21 | Browser manager list, detail, impact and history. HTTP projections checked against sensitive markers. |
| AC22 | Browser. Both roles previewed and saved drafts. The manager reopened their saved version without publishing. |
| AC23 | HTTP. Text, image, document and secure link examples, malformed drafts and submission validation. |
| AC24 | HTTP and UI. Collaborating writers, optimistic conflicts, frozen edits and unsaved navigation. |
| AC25 | Browser. Manager confirmed the exact saved version and examples, then received 202. HTTP repeat submission reused one operation. |
| AC26 | HTTP and browser fixtures. Sanitized rejection, pause, rate limit, retry and uncertain outcome. |
| AC27 | Browser and DB. Simulated approval left zero grants for the new manager template. HTTP tests retained the predecessor grant and blocked disabled writes. |
| AC28 | Browser Admin simulated publication, withdrawal and retirement. Other grant transitions covered by catalog tests. |
| AC29 | Browser, DB, HTTP and UI. Aggregate overview, business date filtering, stale and unavailable data. |
| AC30 | Browser, DB, HTTP and UI. Application status and published versions with restricted columns excluded. |
| AC31 | Browser, DB, HTTP and UI. Grouped usage and exceptions. Restricted reader exercised on all four areas. |
| AC32 | HTTP and UI. Manager authoring and review with provider inventory, send, stop and grant routes denied. |
| AC33 | Browser and UI. Role-aware navigation and personal session controls. Six direct restricted reads returned 403. |
| AC34 | UI. Direct links, keyboard, mobile, theme, blocked prefetch and late-response tests. |
| AC35 | HTTP. Runtime endpoint inventory, concrete targets, all Admin-only methods and proof preparation checked. |
| AC36 | HTTP and DB. CSRF, fresh authentication, input digest, expiration and proof consumption. |
| AC37 | Browser on two replicas. Disable invalidated access immediately. DB held a real edit at final validation and verified rollback. |
| AC38 | Browser. Restore preserved the manager and rejected the prior session with 401. Fresh sign-in worked. |
| AC39 | DB. Competing transitions and forced audit failure verified transactional rollback and version fencing. |
| AC40 | HTTP and UI. Actor and target, safe audit projections and leak markers. No invitation header or fragment markers appeared in sampled local host logs. External proxy and APM capture remain unverified. |
| AC41 | DB. Upgrade invalidated old attempts, proofs and sessions. Restored simulation copy mapped one reviewed Admin, then zero on repeat and zero for a manager. |
| AC42 | Browser. Second role-aware replica with both switches off rejected redemption and enforced manager denials. Schema downgrade refused. Full hosted ingress failover remains unverified. |
| AC43 | Admin browser journeys and regression suites for product credentials, dispatch, budgets, webhooks and publishers. |

## Local performance comparison

Release builds at `8d09a1b` and `6c53f9e`. Three fresh processes per build in ABBAAB order, tiering off.
Each discarded a warm-up host and five cycles per measured host. Values are pooled nearest-rank
p50 / p95 / p99 milliseconds with TestServer, in-memory EF and simulated Identity. Individual medians
increased by 0.020–0.099 ms. These measurements exclude real network, database locks and link receipts.

| Admin request | Sample count per build | Before | After |
|---|---:|---|---|
| Session | 420 | 0.185 / 0.226 / 0.482 | 0.205 / 0.253 / 0.849 |
| Templates | 420 | 0.358 / 0.440 / 1.017 | 0.378 / 0.460 / 1.296 |
| Detail including proof | 420 | 1.285 / 1.950 / 2.266 | 1.363 / 2.101 / 2.541 |
| Draft update | 420 | 0.684 / 1.167 / 1.578 | 0.730 / 1.291 / 1.838 |
| Sign-in and session | 240 | 1.393 / 2.159 / 3.941 | 1.492 / 2.117 / 2.488 |
| New overview on 100 rows | 420 | — | 0.350 / 0.438 / 0.916 |

A separate PostgreSQL plan check on a small synthetic dataset used one statement for applications,
two each for overview and exceptions and four for filtered usage, excluding authentication. Ordinary
session reads continue to check the live role and access version in the existing compiled query.
Production-scale timings, database contention and failover measurements remain release checks.
