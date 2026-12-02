# Progress — axil-rep-BE

- Last updated: 2026-12-03
- Repository: axil-rep-BE (https://github.com/mohamedelshorbagi/axil-rep-BE)
- Source of truth for tasks: Plane project `axil-rep` (identifier `AXILR`)
- Status terms (identical in all five repos): Backlog, Ready for Development, In Progress, In Review, Changes Requested, Ready to Merge, Done, Blocked. A task is Completed only when its PR is merged into `dev`.

## Repository state
Repository has `dev`, the workflow documentation and (on branch feature/AXILR-42-be-scaffold, in review) a .NET 10 solution skeleton. No CI yet. GitHub blocks force-push and deletion on `dev` only; PR-only is a team rule.

## Completed tasks
None.

## In progress
- AXILR-42 part 1 (scaffold only): solution AxilRep.slnx with Domain, Application, Infrastructure, Api; GET /health; separate SMS service (ISmsSender, Sms:Provider config, log-only stub, SmsMessage entity for the sms_messages table, in-memory store for now). Not done yet: authentication, Identity, JWT, EF Core, Hangfire, xUnit tests. Reason: NuGet (api.nuget.org) is blocked in the workspace, so no package could be restored. Checks run: `dotnet build` succeeded (0 warnings, 0 errors); API started and /health returned 200; unknown Sms:Provider fails at start with a clear message; a scratch console check (not committed) confirmed SmsService stores/sends/marks Sent and the retry limit. Unit tests: not run, no test project.

## Waiting for review
None.

## Blocked
None recorded. All tasks are blocked in practice until the repository has `dev` and the stack is approved.

## Merged PRs
None.

## Known issues
- Stack decisions D1-D7 approved on 2026-12-02; package versions are pinned by the scaffold task. Items marked proposed in STACK.md still need confirmation.
- BRD/SRS not yet reconciled with the Plane backlog.
- Assumed items to confirm: medical rep GPS zone 200 m; offline conflict rule.
- GitHub CI is deferred by the owner; no automatic checks run yet.

## Pending tasks (all Backlog)
| Plane ID | Task | Story | Status |
|---|---|---|---|
| AXILR-42 | Authentication API and role/scope authorization (scaffold part 1 in review) | S1.1 | In Progress |
| AXILR-46 | User, role and module-configuration APIs with audit logging | S1.2 | Backlog |
| AXILR-48 | Per-company configuration | S1.3 | Backlog |
| AXILR-51 | Product catalog API with availability | S2.1 | Backlog |
| AXILR-53 | Pricing and loyalty rules plus master data | S2.2 | Backlog |
| AXILR-56 | Pharmacy registration, duplicate matching, accept/reject with SMS link | S3.1 | Backlog |
| AXILR-60 | Order placement: server-side pricing, split pre-order, reservation, saved carts, reorder | S3.2 | Backlog |
| AXILR-63 | Order tracking, cancellation rules, issue reports, status events | S3.3 | Backlog |
| AXILR-65 | Order desk API | S4.1 | Backlog |
| AXILR-67 | Special discount request/decision workflow | S4.2 | Backlog |
| AXILR-69 | Delivery and check-in service | S4.3 | Backlog |
| AXILR-72 | Inventory service | S5.1 | Backlog |
| AXILR-74 | Fulfilment API: prepare, short-pick, dispatch, sample issue | S5.2 | Backlog |
| AXILR-77 | Doctors and territories API | S6.1 | Backlog |
| AXILR-79 | Weekly plan | S6.2 | Backlog |
| AXILR-81 | Visit service | S7.1 | Backlog |
| AXILR-84 | Sample balances and deck library | S7.2 | Backlog |
| AXILR-86 | Marketing activities, cost and ROI | S8.1 | Backlog |
| AXILR-88 | Rep targets, achievement and expenses | S8.2 | Backlog |
| AXILR-90 | Returns workflow | S9.1 | Backlog |
| AXILR-92 | Loyalty points ledger, supplier invoices and offers | S9.2 | Backlog |
| AXILR-94 | Notification service (in-app, push, SMS) | S10.1 | Backlog |
| AXILR-96 | Offline sync endpoints and reports API | S10.2 | Backlog |

## Next recommended tasks
Foundation first, after the scaffold/stack approval and `dev` exist: the tasks of story S1.1 for this repo (AXILR-42 Authentication API and role/scope authorization), then the rest in story order. Respect dependencies: a DB schema task precedes its BE task, which precedes its client tasks.
