# CLAUDE.md — axil-rep-BE

Every Claude session MUST read this file first, then the docs listed in "Read before any task". If a doc contradicts this file, stop and ask.

## Repository purpose
ASP.NET Core backend: the single system of record and the only component allowed to write to the database. Owns authentication, role/scope authorisation, pricing, order and stock rules, notifications, sync and reporting for the web and both mobile apps.

AXIL-REP is the production system built from the MedicalTech V1 prototype. It has five repositories sharing one Plane project `axil-rep` (identifier `AXILR`): axil-rep-FE, axil-rep-BE, axil-rep-DB, axil-rep-Mobile, axil-rep-Mobile-ph. This is `axil-rep-BE`; the others are: axil-rep-FE, axil-rep-DB, axil-rep-Mobile, axil-rep-Mobile-ph.

## Approved technology stack
Decisions D1-D7 and the technology table are in `docs/STACK.md`; that file is the source of truth and it marks what is decided, what is only proposed, and which versions are verified. Pin the exact versions of any package in the scaffold task from the package manager, never from memory. Do not add a dependency, framework or version that `docs/STACK.md` does not list. If a task needs something unapproved, stop and ask.

## Architecture
Layered service. Business rules live in Domain/Application and are covered by unit tests: the price engine, the order state machine, stock reservation/deduction and point accrual/expiry. Stock reservation and dispatch must be transactional so concurrent requests can never oversell or deduct twice. Mutating endpoints that the field app can replay offline must be idempotent via client-generated IDs. Notification, SMS and push providers sit behind interfaces so each company can use its own. Per-company values (branding, thresholds, rates, credentials) come from configuration/environment, never from code.

## Folder structure
```text
(proposed, pending approval; becomes real when the scaffold task merges)
src/Api             controllers/endpoints, auth, middleware, OpenAPI
src/Application     use cases, pricing engine, order state machine, validators
src/Domain          entities, value objects, domain rules (no framework deps)
src/Infrastructure  data access, SMS/push gateways, file storage, jobs
tests/              unit and integration tests mirroring src/
```

## Project conventions and business rules
- Price order: product discount, then 2% cash discount, then special discount, then points. The server recalculates every price; client totals are never trusted.
- Special discount: the pharmacy only asks (optional note, no percentage). The sales manager approves with a percentage or EGP value (no cap) or rejects with a reason. The order waits in `awaiting` until decided. Threshold default EGP 5,000 (configurable).
- Points: 1 point per EGP 10 of delivered orders and approved supplier invoices; 1 point = EGP 0.10; points expire after 12 months. All rates come from per-company configuration.
- Order states: preorder, requested, awaiting, accepted, preparing, ontheway, delivered, cancelled, rejected. A pharmacy may cancel only in requested, awaiting or preorder.
- Stock: reserved when the order is placed, deducted when it goes out for delivery, picked first-expiry-first by batch. Available = on hand minus reserved. At 0 available a product becomes Pre-order; pre-orders auto-release when stock is received.
- GPS: sales rep delivery check-in zone 50 m (farther allowed with a reason and flagged to the supervisor). Medical rep visit zone 200 m is ASSUMED and must be confirmed against the BRD; keep it configurable.
- Marketing ROI = (increase - cost) / cost against the preceding equal period. A pharmacy linked to several doctors counts once in team and rep totals.
- White-label: one product deployed separately per company, each with its own database, branding, SMS/push credentials and store apps. No company name, logo, colour or credential may be hard-coded.
- Languages: English and Arabic with full RTL in every client.
- V2 (out of scope for V1): voice-note transcription and automated WhatsApp notifications. A user-initiated WhatsApp share of a deck from the field app is in scope.
- Source of truth: BRD, Requirements Specification V1 and SRS are authoritative (not yet reconciled with the Plane backlog). The MedicalTech V1 prototype (Claude artifact de6b7f0d-1f08-4d0b-affd-6c9694f1eef5) is the UX and rule reference and is READ-ONLY: never edit it or old chats.

## Read before any task
- `docs/README.md`
- `docs/STACK.md`
- `docs/ARCHITECTURE.md`
- `docs/DEVELOPMENT_WORKFLOW.md`
- `docs/GIT_WORKFLOW.md`
- `docs/PLANE_WORKFLOW.md`
- `docs/CODING_STANDARDS.md`
- `docs/TESTING.md`
- `docs/INTEGRATION.md`
- `docs/PROGRESS.md`

## Plane task workflow (summary; details in docs/PLANE_WORKFLOW.md and docs/DEVELOPMENT_WORKFLOW.md)
1. Pick a task labelled `Backend` in the Plane project `axil-rep` (identifier `AXILR`), whose title starts with the repo tag for this repo. Read description, acceptance criteria and dependencies. Do not start if a mandatory dependency is not Done.
2. Set it to In Progress only when development actually starts.
3. Branch from latest `dev`, develop, test, update `docs/PROGRESS.md`, push, open a PR to `dev`.
4. Only after the PR exists: set the task to In Review with the PR URL. Done only after the PR is merged into `dev`.

## GitHub branch and PR workflow (details in docs/GIT_WORKFLOW.md)
- Never commit or push directly to `dev`. `dev` must only change through PRs (GitHub does not enforce this; it blocks only force-push and deletion). One task, one branch: `feature/AXILR-<n>-short-name`, `bugfix/AXILR-<n>-short-name`, `docs/AXILR-<n>-short-name`, cut from the latest `dev`.
- PR title `[AXILR-<n>] Title`, target `dev`, includes the Plane task ID and URL, summary, changes, testing, dependencies, known issues and acceptance criteria. No force pushes. Never create a second PR for the same task.

## Progress tracking rules
`docs/PROGRESS.md` is mandatory and must be updated on the task branch before pushing. Every entry references its Plane ID. A task is Completed only when its PR is merged into `dev`. Do not edit another repository's progress file.

## Testing requirements
unit tests for every business rule, integration tests against a real PostgreSQL instance for stock concurrency, idempotent sync and authorisation (403 for out-of-scope data), and contract tests for the published API. See `docs/TESTING.md`. Never claim a check passed unless you ran it and saw it pass.

## Security requirements
Server-side authorisation on every endpoint by role and scope; validate all input; rate-limit unauthenticated endpoints (pharmacy registration); restrict upload file types and sizes; never return secrets; audit-log administrative changes; no secrets in source control. Never commit secrets, tokens, real personal data or per-company credentials.

## Definition of Done
- All acceptance criteria in the Plane task are met and each is addressed in the PR description.
- Build, tests, lint/static analysis that exist for this repo were actually run and pass; results recorded.
- No secrets in the diff; no unrelated changes; no unapproved dependencies.
- `docs/PROGRESS.md` updated and included in the PR; other docs updated if behaviour or architecture changed.
- PR targets `dev`, is approved and merged; Plane task moved to Done with the merged PR URL.

## Hard stops
Ask the user before: initialising a remote, creating or protecting `dev`, adding an unapproved dependency, changing another repository, or doing anything outside the task scope. Plane task IDs look like `AXILR-<number>` (the number is the work item's sequence ID).
