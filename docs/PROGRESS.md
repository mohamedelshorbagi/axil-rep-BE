# Progress — axil-rep-BE

- Last updated: 2026-12-04
- Repository: axil-rep-BE (https://github.com/mohamedelshorbagi/axil-rep-BE)
- Source of truth for tasks: Plane project `axil-rep` (identifier `AXILR`)
- Status terms (identical in all five repos): Backlog, Ready for Development, In Progress, In Review, Changes Requested, Ready to Merge, Done, Blocked. A task is Completed only when its PR is merged into `dev`.

## Repository state
Repository has `dev`, the workflow documentation and (on branch feature/AXILR-42-be-scaffold, in review) the .NET 10 solution with authentication. No CI yet. GitHub blocks force-push and deletion on `dev` only; PR-only is a team rule.

## Completed tasks
- AXILR-42 scaffold, separate SMS service and authentication API (merged PR #4).

## In progress
None.

## Waiting for review
- AXILR-94 Notification service: in-app inbox (list, unread count, mark read, read all), device tokens (register/remove), EN/AR templates with placeholders, push abstraction with log-only stub (`Push:Provider`), SMS written to the separate `sms_messages` table through EF Core, automatic retry worker (`Sms:RetryIntervalSeconds`, `Sms:MaxAttempts`), manual resend, SMS report API (`/sms/messages`, `/sms/report`, `/sms/messages/{id}/resend`; permissions `sms.view`, `sms.resend`).
- AXILR-46 Admin APIs with audit logging: users (list/search/page, get, create, update, activate/deactivate, roles, scopes, resend set-password link), roles with their permissions (list, replace a role's permissions; the `admin` role is locked), permissions list, modules (list, switch on/off), audit log query (`/admin/audit`, filters entity type, entity id, actor, action, date range, paging). Permissions `users.manage`, `roles.manage`, `modules.manage`, `audit.view`. Every change writes its `audit_log` row in the same database transaction as the change (before/after JSON, actor, IP). Deactivating a user revokes all their refresh sessions. `RequireModule("code")` endpoint filter answers 404 for a switched-off module (ready for the module APIs; no module-bound route exists yet). Rules: e-mail or phone required, unique e-mail (case-insensitive) and phone, manager must exist and cannot create a reporting loop, a global scope has no reference and stands alone, an admin cannot deactivate themselves or drop their own admin role.
- AXILR-53 Pricing and loyalty rules plus master data. `GET/PUT /admin/pricing-rules[/{key}]` (permission `pricing.manage`): cash discount %, special-discount threshold, point value, EGP per point, points expiry months. The five rules are fixed (no create or delete); values are validated (non-negative, at most 4 decimals, percent <= 100, expiry whole months 1..120, EGP per point > 0). `PricingService.GetSnapshotAsync` reads the saved rules on every call (no cache), so a new order uses an edit at once; AXILR-60 order placement should use it. Master lists areas, specialties, classes (kind doctor|pharmacy, immutable), expense types and product lines: `GET /master/{list}` for any signed-in user (inactive rows only with `master_data.manage`, `?kind=` for classes), `POST/PUT/DELETE /admin/master/{list}` (permission `master_data.manage`). Codes are unique (classes: per kind), areas form a tree without loops, deleting an item that is in use answers 409 (deactivate instead). Every change is audited in the same transaction. Needs DB PR #11 (permission seed). Tests: 143 with a real PostgreSQL.
- AXILR-51 Product catalog API (module `catalog`; a switched-off module answers 404). Read for every signed-in user and app: `GET /catalog/products` (`lineId`, `search` on code, English and Arabic name, `includeInactive` only with `catalog.manage`, `skip`/`take` capped at 200) and `GET /catalog/products/{id}`. Each product carries `availabilityOverride` (auto, available, unavailable), `availableStock` and the derived `preOrder` flag: unavailable = pre-order; available = in stock; auto = pre-order when known available stock is 0 or less. Stock comes from `IStockAvailability`; until the inventory service (E5, AXILR-71+) implements it, `NoStockAvailability` reports nothing and auto products count as in stock. Writes: `POST /admin/products`, `PUT /admin/products/{id}` (permission `catalog.manage`; an edit never changes the override) and `PUT /admin/products/{id}/availability` (permission `catalog.availability`, held by warehouse manager and admin). No delete: deactivate instead. Rules: unique code, existing product line, prices 0..9,999,999,999.99 with 2 decimals, discount 0..100. Every write is audited in the same transaction (`product.create`, `product.update`, `product.availability`). Needs DB PR #12 (permission seed). Tests: 173 with a real PostgreSQL.
- AXILR-56 Pharmacy registration with duplicate matching, accept and reject. Public (anonymous, rate limited per IP, `Registration:RateLimitPerHour` default 20): `POST /public/registrations` (multipart/form-data) and `GET /public/registrations/{id}?phone=` (status and rejection reason; the phone must match, else 404). A request names an existing pharmacy code (`requestedCode`, no details or files needed) or carries a new pharmacy (name, ownerName, licenseNo, commercialRegister, taxNo, areaId, address, optional latitude+longitude, and files `license`, `commercialRegister`, `taxCard` once each, up to 3 `other`). Files are JPEG, PNG or PDF decided by the first bytes (name and content type are not trusted), at most `Registration:MaxFileBytes` (5 MB) each; the size is checked before reading. A phone with a waiting request or an existing account, and a code already taken or waiting, answer 409. Staff (permission `registrations.review`: admin and tele sales): `GET /admin/registrations` (status, search, skip/take, `possibleMatch` flag), `GET /admin/registrations/{id}` (fields, documents, matches), `GET .../documents/{documentId}` (download), `POST .../accept` (`pharmacyId` to link a match or `newCode`, else the next `PH-00001`), `POST .../reject` (`reason`, `sendSms`). Matches are pharmacies without an account that share the last 10 digits of the phone, license, tax number, commercial register or a name that contains or is contained in the other. Accept creates the pharmacy when needed, the sign-in account (phone, role pharmacy, must set password, pharmacy scope), links the documents, approves the request and writes the audit row in one transaction; the password-link SMS goes out after the commit and a failed SMS never undoes the approval (`passwordLinkSent` says which). Reject needs a reason of `validation.rejection_reason_min_chars` (default 10) to 500 characters and optionally sends an SMS (`registration_rejected`). Documents are stored by `IDocumentStorage`; the default writes to local disk under `Storage:Root` with generated names inside the root (AXILR-125 replaces it with cloud storage and retention). Needs DB PR #13 (permission seed). Tests: 204 with a real PostgreSQL.
- AXILR-57 (BE part) `GET /public/registrations/areas`: anonymous list of the active areas (id, code, English and Arabic name) so the public registration form can offer them. Same rate limit as the other public registration routes. Tests: 205.
- AXILR-60 Order placement. Module `orders`, every signed-in user. `POST /orders/quote` prices a cart without saving; `POST /orders` places it and returns the main order and, when part is out of stock, a linked pre-order as a second item; `GET /orders/{id}` (the order and its split parts); `POST /orders/{id}/reorder` (the original quantities at today's prices, `unavailable` lists products that were deactivated); `GET/POST /saved-carts`, `GET/PUT/DELETE /saved-carts/{id}` (name unique per pharmacy ignoring case and spaces, at most 50 carts, 100 lines). The request carries only product ids and quantities, the payment method (cash or credit), optional points, a note and an optional `clientOrderId`: prices, discounts and totals are always calculated by the server (`PriceEngine`) from the catalog and the pricing rules. Order of discounts: product discount per line, then the cash percent of the remaining total (cash only), then special (zero at placement, set later by the sales manager), then points. Rounding: the net unit price of each line and the cash discount of the order are rounded to 2 decimals, half away from zero; line totals are exact multiples so lines always add up to the total. Split: per line, `unavailable` goes to pre-order, `available` stays in stock, and with `auto` unknown stock counts as in stock, stock 0 is pre-order and partial stock splits the quantity. The in-stock part is a `requested` order and is reserved through `IStockReservation`; the rest is a `preorder` order with `parent_order_id`; points are used on the first order. Replaying a request with the same `clientOrderId` returns the same orders (also when two arrive at once, by the primary key). A pharmacy account orders for its own pharmacy (the pharmacy whose `app_user_id` is the user); staff with permission `orders.place_for_pharmacy` order for a named pharmacy inside their area scope (`placedByRep`). Placeholders until their tasks land: `IPointsBalance` (AXILR-118, nobody has points yet, so points requests answer 400) and `IStockReservation` (AXILR-72, reserves nothing). Needs DB PR #14 (merged). Tests: 261 with a real PostgreSQL.
  - Known gaps: the set-password link is sent by SMS only; a user with no phone gets `passwordLinkSent: false` (no e-mail channel yet). Creating roles is not offered (roles are seeded by axil-rep-DB). Company settings other than module switches have no admin endpoint yet (the store already accepts an audit record for them).
  Checks run (manual, no CI): `dotnet build` 0 errors; `dotnet test` 62 passed with a real PostgreSQL 16.15 holding the axil-rep-DB V001-V006 schema, 54 passed and 8 skipped without a database.
  Not done: FCM adapter (needs a Google package not yet approved; only the log-only stub exists), delivery-status callbacks from an SMS provider, event subscriptions from order/registration/discount flows (those flows do not exist yet), Hangfire (a plain background worker is used), PostgreSQL 18 run. The permissions `sms.view` and `sms.resend` must be seeded by the axil-rep-DB repo (separate PR).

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
| AXILR-42 | Authentication API and role/scope authorization | S1.1 | In Review (PR #4) |
| AXILR-46 | User, role and module-configuration APIs with audit logging | S1.2 | In Review |
| AXILR-48 | Per-company configuration | S1.3 | Backlog |
| AXILR-51 | Product catalog API with availability | S2.1 | In Review |
| AXILR-53 | Pricing and loyalty rules plus master data | S2.2 | In Review |
| AXILR-56 | Pharmacy registration, matching, accept/reject | S2.3 | In Review |
| AXILR-56 | Pharmacy registration, duplicate matching, accept/reject with SMS link | S3.1 | Backlog |
| AXILR-60 | Order placement: server-side pricing, split pre-order, reservation, saved carts, reorder | S3.2 | In Review |
| AXILR-63 | Order tracking, cancellation rules, status events (issue reports waiting for a DB table, see notes) | S3.3 | In Review |
| AXILR-65 | Order desk API | S4.1 | In Review |
| AXILR-67 | Special discount request/decision workflow | S4.2 | Done |
| AXILR-72 | Inventory service (stock, batches, holds, pre-order release) | S5.1 | Done |
| AXILR-74 | Fulfilment API (prepare, short-pick, dispatch) | S5.2 | Done |
| AXILR-162 | GET /fulfilment/delivery-reps (active sales_rep users; role to be confirmed) | S5.2 | Done |
| AXILR-69 | Delivery and check-in service | S4.3 | Backlog |
| AXILR-72 | Inventory service | S5.1 | Backlog |
| AXILR-74 | Fulfilment API: prepare, short-pick, dispatch, sample issue | S5.2 | Backlog |
| AXILR-77 | Doctors and territories API | S6.1 | Done |
| AXILR-163 | Doctors lookups: reps to assign, pharmacies to link (role medical_rep assumed) | S6.1 | Done |
| AXILR-79 | Weekly plan | S6.2 | Done except plan-vs-actual and unplanned visits (they wait for the visit schema, AXILR-110) |
| AXILR-81 | Visit service | S7.1 | Backlog |
| AXILR-84 | Sample balances and deck library | S7.2 | Backlog |
| AXILR-86 | Marketing activities, cost and ROI calculation | S8 | In Review |
| AXILR-88 | Rep targets, achievement and expenses | S8.2 | Backlog |
| AXILR-90 | Returns workflow | S9 | In Review |
| AXILR-92 | Loyalty points ledger, supplier invoices and offers | S9.2 | Backlog |
| AXILR-94 | Notification service (in-app, push, SMS) | S10.1 | In Review |
| AXILR-96 | Offline sync endpoints and reports API | S10.2 | Backlog |

## AXILR-63 notes
- `GET /orders` (own orders, newest first, `status`/`skip`/`take`; staff add `pharmacyId`), `GET /orders/{id}/timeline`, `POST /orders/{id}/cancel`.
- `OrderStateMachine` holds the lifecycle; a real-database test compares it with the V007 trigger for every pair of statuses.
- Cancelling is allowed in pre-order, requested and awaiting only. The status change and its history row are one transaction guarded by the current status, so two people cannot both move an order. Stock release and the notification run after it and can never undo it.
- Status events go through `IOrderEvents` (notification to the pharmacy account, in its language). A change the pharmacy made itself is not announced back to it.
- Not done: issue reports need a table that is not in the DB repo; points refund on cancel waits for AXILR-118; the stock release is a no-op until AXILR-72.

## AXILR-65 notes
- `GET /desk/orders` (status, pharmacyId, areaId, orderNo, skip, take), `GET /desk/orders/{id}`, `PUT /desk/orders/{id}/quantities`, `POST /desk/orders/{id}/accept|reject|cancel`. All need the permission `orders.desk`, the `orders` module, and only show pharmacies in the caller's area scope (other areas answer 404).
- Queue (`status=requested` or `awaiting`) is oldest first; every other view newest first.
- Quantity edit: only while `requested`, only downwards (0 takes a line out, at least one line must stay), reason required. Totals are worked out again from the prices and cash discount the order already holds. Refused when a special discount is set or the points used would exceed the new total. The reservation is resized (hook) and the edit is written to the audit log.
- Accept: `requested` to `accepted` (the warehouse queue); lines not edited are accepted as requested. Reject: reason required, stored in `reject_reason`. Cancel: same rule as the pharmacy (before acceptance). All three go through the same guarded transition as AXILR-63, release or keep stock, and notify the pharmacy.
- Needs from other repos (not done here): the permission `orders.desk` (and `orders.place_for_pharmacy`) in the DB seeds, and real stock behind `ResizeAsync` and `ReleaseAsync` (AXILR-72).

## AXILR-67 notes
- Pharmacy: `GET /orders/{id}/special-discount` (status, whether it can ask, the threshold), `POST /orders/{id}/special-discount` with an optional note (max 500). Only an order in `requested` whose net is above the company threshold (`special_discount_threshold_egp`) can ask; one request per order, ever (a rejected one cannot be asked again). Asking moves the order to `awaiting`.
- Manager: `GET /special-discounts` (status, skip, take; oldest pending first), `GET /special-discounts/{orderId}`, `POST /special-discounts/{orderId}/approve` (`kind` percent or egp, `value`) and `/reject` (`reason`). Needs permission `orders.special_discount.decide`, the `orders` module and area scope (other areas answer 404).
- Price: the special discount comes after the product discount and cash discount and before points, so its base is gross less product discount less cash discount. It may not be more than that base, or more than that base less the points already used. Percent amounts are rounded to 2 decimals, half away from zero.
- Approve or reject returns the order to `requested` (the desk can then accept it); the decision is final and the order must still be `awaiting`, otherwise 409. The desk cannot edit quantities once a special discount is set (AXILR-65 rule).
- The pharmacy gets an SMS (`special_discount.decided`, in its language); a failed SMS never undoes the decision.
- Tested: service rules, API, and a real PostgreSQL run against the V008 guard trigger.
- Needs from other repos (not done here): the permission `orders.special_discount.decide` in the DB seeds (waiting for the user's answer on the permission-seed PR).

## AXILR-72 notes
- Warehouse (module `warehouse`): `GET /inventory/stock` (search, lowOnly, skip, take), `GET /inventory/stock/{productId}`, `.../batches`, `GET /inventory/movements` need `inventory.view` or `inventory.manage`. `POST /inventory/receive|count|write-off` and `PUT /inventory/stock/{productId}/min-level` need `inventory.manage`.
- Receive needs batch number, future expiry, units; the same batch number with another expiry is 409. Count and write-off need a note; a write-off cannot exceed the batch or the units other orders hold.
- Holds: placing an order holds as much as is free (never more), resize/release follow cancel, reject and desk edits. Per-product advisory lock plus the V011 guard trigger make overselling impossible; a real-DB test races 20 orders for 10 units.
- Receiving or counting stock up releases waiting pre-orders, oldest first, only when every line can be held in full (status preorder to requested, pharmacy notified best-effort). Failed audit or notification never undoes stock changes.
- `InventoryStockAvailability` / `InventoryStockReservation` replace the no-op stock services: products with no batch now show 0 available (so the shop treats them as pre-order).
- `IInventoryStore.IssueAsync` (earliest expiry first, expired batches skipped) is ready for AXILR-74 fulfilment; `ReturnInAsync` for returns.
- Needs from other repos (not done here): permissions `inventory.view` and `inventory.manage` in the DB seeds.

## AXILR-74 notes
- Warehouse (module `warehouse`, permission `fulfilment.manage`): `GET /fulfilment/orders` (status accepted|preparing|ontheway|delivered, default accepted, oldest-first is not applied), `GET /fulfilment/orders/{id}` (pick plan + receipt data: lines, batches earliest expiry first, expired never offered, `canDispatch`, rep), `POST .../prepare`, `POST .../short-pick`, `POST .../dispatch`.
- Prepare: accepted to preparing; repeating it is harmless.
- Short-pick (only while preparing, reason required): lowers the sent quantity of some lines; the order is re-priced (same rules as the desk edit; refused when a special discount is set), the rest becomes a pre-order linked to the order (same prices and cash discount, no points), holds shrink to what is sent, the pharmacy is notified. One transaction.
- Dispatch `{deliveryRepId}`: one transaction takes the order row lock, takes the stock out of the batches (earliest expiry first, expired skipped), moves preparing to ontheway with its history row and creates the delivery assignment. Not enough sellable stock rolls everything back (409; send less or receive stock). Repeating for the same rep changes nothing; another rep gets 409. Tested with 5 simultaneous dispatches.
- Not done (blocked): sample issue per rep allocation needs the samples tables (DB task 111). Receipt is returned as data for the print screen (AXILR-75).
- Needs from other repos: permission `fulfilment.manage` in the DB seeds.

## Next recommended tasks
Foundation first, after the scaffold/stack approval and `dev` exist: the tasks of story S1.1 for this repo (AXILR-42 Authentication API and role/scope authorization), then the rest in story order. Respect dependencies: a DB schema task precedes its BE task, which precedes its client tasks.

## AXILR-77 notes
- Module `doctors`. Permissions: `doctors.view` (a rep: sees only the doctors currently assigned to them) and `doctors.manage` (a manager: sees and changes the doctors of their area scopes; a global scope sees all). Both permissions still need DB seeds.
- `GET /doctors` (search, areaId, specialtyId, classId, repId, unassigned, includeInactive, skip, take; page limit 100), `GET /doctors/{id}`, `GET /doctors/{id}/pharmacies`; manage only: `POST /doctors`, `PUT /doctors/{id}`, `POST` and `DELETE /doctors/{id}/pharmacies[/{pharmacyId}]`, `PUT /doctors/{id}/rep` (repId or null; moving keeps the history), `GET /doctors/{id}/assignments`, `GET` and `PUT /reps/{repId}/areas`.
- Scope is applied in the service on every read and write. A doctor outside the caller's scope answers 404; a rep asking for other reps' doctors, unassigned ones or inactive ones still gets only their own. A manager cannot create or move a doctor into an area outside their scope (403). A doctor with no area is visible only to global managers.
- Assignment, unassignment, pharmacy links and territory changes write an audit record in the same transaction; repeating a change writes nothing. Two people moving the same doctor take turns (row lock), tested against PostgreSQL.
- Doctors are entered one by one (no bulk import). Change suggestions and approval are a separate task (G5/G8).
- Not done here: DB permission seeds for `doctors.view` and `doctors.manage`.

## AXILR-79 notes
- Permissions assumed: `plans.edit` (a rep plans their own weeks) and `plans.review` (a manager decides plans of reps whose territory is in their scope; global sees all). They are not seeded yet (DB follow-up with the other pending permission codes). Module `weekly_plans`.
- Rep: `GET /plans/mine/options`, `GET|PUT /plans/mine/{weekStart}`, `POST /plans/mine/{weekStart}/submit`. Manager: `GET /plans`, `GET /plans/{id}`, `GET /plans/{id}/options`, `POST /plans/{id}/approve` (optional full new content = approve with changes) and `POST /plans/{id}/reject {reason}`. A rep can also read their own plan by id.
- Rules: a plan starts on the company's first day of the week (setting `planning.week_start_day`, ISO 1-7, default 7 = Sunday, as in the prototype); days inside the week; visits only on field days; only the rep's assigned doctors and linked pharmacies; a doctor or pharmacy once a day; a visit outside the doctor's weekdays or time window is flagged and needs a reason; at least one visit to send; submitted and approved plans cannot be edited by the rep; a rejected plan goes back to draft when the rep saves it; a manager cannot decide their own plan. Reject reason minimum = `validation.rejection_reason_min_chars` (default 10), maximum 500.
- Approval with changes records what changed (added, removed, moved, day types) as an `edited` event, and the rep is notified (`plan.approved`, `plan.approved_changes`, `plan.rejected`); a failing notification never undoes the decision.
- Not done: plan-vs-actual and unplanned visits (need the visit tables, AXILR-110/81); road distance and automatic route options (G6, AXILR-137); manager copy-week.

## AXILR-149 notes
- `GET/PUT /pharmacies/{id}/sms-switches` (permission `orders.desk`, module orders): the three switches (specialDiscount, offers, points); a change is saved with an audit row `pharmacy.sms_switches` in one transaction; an unchanged PUT writes nothing.
- `NotificationService` asks the switch store before sending an SMS: `special_discount.decided` follows the special-discount switch, events starting `offer.` the offers switch, `points.` the points switch. All other events (password links, resets, order updates) always go out. The in-app notification and push are never affected.
- If the switches cannot be read the SMS is still sent (a lost message is worse than an extra one).
- Offer and points event types (`offer.*`, `points.*`) have no templates yet; they follow when AXILR-92 adds them.
- Tests: 8 rule cases, service/API tests, real-DB round trip (626 total pass). `EfPlanTests.Submitting_once_then_approving...` is order-flaky on same-timestamp history events (pre-existing, seen once, passed on re-run).

## AXILR-127 notes
- Endpoints under `/sales` (module orders): `GET /sales/areas`, `POST/PUT /sales/areas[/{id}]` (code unique, EN/AR names, active), `GET /sales/pharmacies` (search, salesAreaId, userId, unassigned, paging), `PUT /sales/pharmacies/{id}/sales-area`, `PUT|DELETE /sales/pharmacies/{id}/{tele_sales|sales_rep}`, `GET /sales/pharmacies/{id}/assignments` (history).
- Permissions: `sales_areas.manage` (everything) and `sales_areas.view` (own pharmacies only). The codes are not seeded yet (see questions).
- Scope is applied in the service on every read and write: a manager sees and changes pharmacies whose geographic area is in their scopes (global = all); anyone else sees only pharmacies where they hold an open tele sales or sales rep assignment, and the userId/unassigned filters are ignored for them. A pharmacy outside the caller's scope answers 404.
- Assigning ends the open row of that role and opens a new one in one transaction with the audit row (`pharmacy.assign` / `pharmacy.unassign` / `pharmacy.sales_area` / `sales_area.create|update`); repeating the same assignment writes nothing. History stays (DB triggers forbid deleting or editing it).
- Not checked: that the assigned user holds a tele sales / delivery rep role (role codes to be confirmed). Other modules do not yet filter by these assignments (orders desk still scopes by geographic area).
- Follow-up fix (same task): the plan history query now orders events written in one transaction as submitted/reopened, edited, then approved/rejected (they share a timestamp and used to tie-break on a random id, which made `EfPlanTests.Submitting_once...` fail intermittently). The sales-area audit test counts rows by its own entity id so re-runs on the same database stay green.

## AXILR-86 notes
- Endpoints under `/marketing` (module marketing). Rep (`marketing.request`): `POST /requests` (own doctors only, idempotent on clientRequestId), `POST /requests/{id}/cancel` (pending only), `POST /requests/{id}/spend` (approved only; amount, date, optional receiptFileId, note). Manager (`marketing.manage`): `POST /requests/{id}/decision` (approve, or reject with a reason), `POST /sales/preview`, `POST /sales`, `GET /roi?from=yyyy-MM&to=yyyy-MM&repId=`. Both: `GET /requests`, `/requests/{id}`, `/requests/{id}/spend` (a rep sees only their own; a manager the requests of doctors in their geographic scope).
- Sales upload: rows `{pharmacyCode, month yyyy-MM, amount}`; the preview marks each row valid/invalid (unknown or out-of-scope pharmacy, bad month, negative amount, duplicate pharmacy+month); the import is all-or-nothing and replaces an existing month; one audit row per upload (max 5000 rows).
- ROI = (increase - cost) / cost where increase = sales in the period minus sales in the preceding period of the same number of months, cost = spend recorded in the period. No cost → ROI is null (never divides by zero). `RoiCalculator` is unit tested (zero cost, negative, rounding to 4 places, period maths across years).
- A pharmacy linked to several doctors counts once in a rep's line and once in the grand total; per-doctor lines sum each doctor's own linked pharmacies. The report covers doctors with an approved request; pharmacies linked only to doctors with no current rep are not in the rep lines.
- Not done: receipt upload/storage (needs the file storage decision, AXILR-125; the API accepts a receiptFileId but does not check it exists beyond the DB foreign key); notifications to the rep on decision (can reuse the notification service next); CSV/Excel parsing (the API takes parsed rows; the FE reads the file).
- Tests: 22 (formula, service, API, real database); full suite 658 pass.

## AXILR-90 notes
- Pharmacy (or staff with `orders.place_for_pharmacy` inside their scope): `POST /returns` (lines: product, quantity, expiry date, batch; optional order of the same pharmacy), `GET /returns`, `GET /returns/{id}`. Tele sales (`orders.desk`, own areas): `GET /desk/returns[/{id}]`, `POST /desk/returns/{id}/decision`. Warehouse (`inventory.manage`): `GET /warehouse/returns` (approved by default), `POST /warehouse/returns/{id}/receive`.
- Approval chooses a replacement per line (default: same product, same quantity; quantity 0 = none). If any replacement is wanted, a **free** replacement order is placed for the pharmacy (list price kept, 100% product discount, net 0, cash), stock is reserved for it and it is moved straight to `accepted`, so the warehouse and delivery handle it like any order; the pharmacy is told through the normal order-status event. Approval is refused with a conflict when stock cannot cover the replacement. If someone else decides the return first, the replacement order is cancelled and its reservation released.
- Rejecting needs a reason. Decisions are final (also enforced by DB triggers).
- Receiving needs a condition and quantity for every line. Sellable goods go back into stock and the movement is logged (`return_in` into the batch with the same number and expiry, otherwise a new batch; a number that clashes with a different expiry goes to a separate `RET-<no>-<line>` batch). Damaged goods are recorded on the return line only; they are not added to stock (there is no damaged-stock store yet).
- Not done: notifying the pharmacy when its return is approved/rejected/received (only the replacement order notifies); idempotent submit (no client id in the schema); attaching photos; credit instead of replacement.
- Failure window: the replacement order is saved before the decision and cancelled if the decision loses; a crash between the two could leave an accepted order without a return (rare, visible in the order desk).
- Tests: 14 (service, API, real database); full suite 672 pass.

## AXILR-88 — Rep targets, achievement and expenses
- `GET /targets?from&to[&repId]` (targets.view or targets.manage; a rep sees only their own), `PUT /targets` (set one), `POST /targets/preview` and `/upload` (checked rows; upload saves only when every row is valid; existing rep+metric+period targets are replaced and counted as `replaces` in the preview). Module `targets`.
- Achievement: `visits` = completed visits in the period; `coverage` = distinct assigned doctors visited / assigned doctors × 100; `value` = net total of orders delivered in the period for pharmacies linked to the rep's doctors (each pharmacy once).
- `POST /expenses` (expenses.submit, receipt = existing stored_file, one claim per receipt, idempotent on `clientClaimId`), `GET /expenses[/{id}]`, `POST /expenses/{id}/decision` (expenses.approve; reject needs a reason; decided once; no self-approval; managers see reps of their areas).
- Open: receipt upload awaits file-storage approval; permission codes not yet seeded; period must match an exact start/end pair.

## AXILR-92 — Loyalty points, supplier invoices and offers
- Ledger is append-only in the database; rates come from the pricing rules (`egp_per_point` 10, `point_value_egp` 0.10, `points_expiry_months` 12). A delivered order earns floor(net / 10) once; a cancelled or rejected order gives back what it redeemed once (an `adjust` entry); checkout redemption is written in the same transaction as the order (`EfOrderStore.PlaceAsync`), and `IPointsBalance` now reads the real balance.
- `GET /points`, `GET /points/ledger` (pharmacy, or staff with `orders.place_for_pharmacy` passing `pharmacyId`), `POST /points/adjust` and `POST /points/expire` (`points.manage`; adjust needs a reason, balance never below zero). Expiry spends the oldest entries first and expires only what is unspent; it is a method plus a manager endpoint because no scheduler is approved yet.
- Supplier invoices: `POST /invoices` (uploaded file id), `GET /invoices[/{id}]` (own), desk `GET /desk/invoices[/{id}]`, `POST /desk/invoices/{id}/decision` (`points.manage`, scoped to the pharmacy's area). A repeated supplier + number is saved and returned in `duplicates` (warn, not block). Approval earns floor(amount / 10) in the same transaction.
- Offers: `/desk/offers` CRUD (draft only editable/deletable), `GET /desk/offers/{id}/preview` (recipients, SMS count, cost estimate from setting `sms.cost_per_message_egp`, default 0), `POST .../send` (once), `POST .../cancel`; `GET /offers/active` for the pharmacy. Notification events `offer.new`, `points.earned`, `points.refunded`, `points.invoice_approved`, `points.invoice_rejected` (SMS follows the pharmacy switches).
- Open: file upload (invoice file ids come from stored_file); permission codes `points.manage`, `offers.manage` not yet seeded; the SMS cost setting is not seeded.

## AXILR-84 — Sample balances and e-detailing decks
- Samples (module `visits`): `GET /samples` (own, or a rep in scope via `repId`), `GET /samples/movements`, `POST /samples/returns` (rep gives units back), `POST /samples/allocations` and `/adjustments` (`samples.manage`; adjustment needs a reason). The balance moves only through the append-only movement log; a move below zero is refused and leaves no trace. Handing samples out on a visit is written with the visit (later task). Allocation does not draw warehouse stock yet.
- Decks (module `decks`): `GET /decks`, `GET /decks/{id}`, `GET /decks/manifest` (latest published version of each active deck, with file id, size and type for offline use), `POST /decks/usage` (batch of per-slide events, idempotent by `clientEventId`, each rejected event reported on its own). Manager (`decks.manage`): create/update/deactivate decks, add a version (next number, draft), publish (locks it), delete a draft, `GET /decks/{id}/usage` (views, total and average seconds per slide).
- Open: file bytes are not served (file storage awaits approval); `samples.manage` and `decks.manage` not seeded.

## AXILR-130 — Pharmacy stock records and pharmacy-visit availability (gap G3)
- Module `visits`. `POST /pharmacy-stock` (rep, `pharmacy_stock.record`): counts for one pharmacy, optional visit id, per-item `clientRecordId` (a retry is counted as a duplicate). Counts are history; `GET /pharmacy-stock/{pharmacyId}` returns the latest per product, `.../products/{productId}` the history. A rep works with pharmacies of their areas or linked to their doctors; a manager with `pharmacy_stock.view` reads pharmacies of their areas.
- `PUT /visits/{visitId}/availability` (own pharmacy visit; a second answer replaces the first; quantity dropped when not available; refused once the visit is completed), `GET` the same path; `POST /visits/{visitId}/photos` (uses an existing stored file id, idempotent by `clientPhotoId`, accepted after completion because phones sync late), `GET` the list.
- Open: the photo file comes from file storage (upload awaits approval); permission codes `pharmacy_stock.record` and `pharmacy_stock.view` not seeded; the visit itself (check-in/complete) is a later task.

## AXILR-135 — Doctor requests, reminders, joint visits and mandatory product rating (gaps G5/G7)
- Module `visits`; permissions `field.rep` (rep) and `field.manage` (manager). Requests: `POST /doctor-requests` (rep, own doctor, idempotent by `clientRequestId`), `GET /doctor-requests` (rep sees own; manager sees reps of their areas), `POST /doctor-requests/{id}/resolve` (`resolve` true or false; declining needs a reason; final once answered; rep is notified).
- Reminders (own only): `GET/POST /reminders` (idempotent by `clientReminderId`), `POST /reminders/{id}/done`, `DELETE`. `POST /reminders/notify-due` (manager) notifies each due, undone reminder once; a scheduler is not approved yet, so it is a button/endpoint.
- Joint visits: `POST /joint-visits` (rep asks another manager, for a planned visit or a visit), `GET /joint-visits?asManager=`, manager `POST .../decide` (accept/decline, once) and `.../done` (after accepting). A duplicate active ask is a conflict.
- Ratings (G7): `PUT /visits/{id}/ratings` (1-5 per product, replaces, locked when the visit is completed), `GET` returns the ratings and the presented products still missing one. `FieldWorkService.CheckCompletableAsync` is the check the visit-completion step must call; there is no visit completion endpoint yet.
- Open: permission codes `field.rep`, `field.manage` not seeded; "presented products" = products with a hand-out (`visit_sample`) in the visit; notification texts for the four new events are my wording.

## AXILR-141 — Master data suggestions and code generation (gap G8)
- Module `doctors`; permissions `master_data.suggest` (rep) and `master_data.review` (reviewer). Code lives in `Suggestions/` (the older `MasterData/` is the lists CRUD).
- `POST /master-data/suggestions` (rep): a change to a doctor they are assigned to or a pharmacy they work with (their areas, or linked to their doctors). Only listed fields: doctor `full_name, title, phone, clinic_address, specialty_id, class_id, patients_per_week, is_prescriber, latitude+longitude`; pharmacy `name, owner_name, phone, address, latitude+longitude` (`GET /master-data/suggestion-fields/{type}`). The BE stores `{field: {from, to}}` from the current row; a value equal to the current one is dropped, nothing left = refused. Idempotent by `clientSuggestionId`.
- `GET /master-data/suggestions` (+ `/{id}`): a rep sees their own; a reviewer sees those for doctors/pharmacies in their areas. `POST .../{id}/review` (approve applies the change in the same transaction; reject needs a reason; final once answered; the proposer is notified). An approval that clashes with the data stays pending (409).
- `POST /master-data/codes/{doctor|pharmacy}` (reviewer): next `DR-`/`PH-` code from the DB sequence (each call uses one number).
- Open: the DB only supports changing existing records (`entity_id` required), so a rep cannot suggest a brand-new doctor or pharmacy yet; permission codes not seeded; creating a doctor/pharmacy does not call the code function yet (no create endpoint uses it).

## AXILR-144 — Forecast and employee sales upload (gap G9)
- Module `targets`. Forecast: `PUT /forecast` (`forecast.manage`): a month (any date in it) and products by id or code with a whole quantity; a second set replaces; month from last month to 24 months ahead. `GET /forecast?from&to&productId` (`forecast.view` or manage).
- Employee sales (`employee_sales.manage`): `POST /employee-sales/preview` and `/upload` take either `rows` (JSON) or `csv` (file text, header `employee_email,month,product_code,quantity,amount`, quoted values and a BOM are handled). Preview gives every row with its line number, the resolved employee/product, whether it replaces a figure, and an error text. Upload saves only when every row is valid, as one import batch; a figure for the same employee, month and product is replaced. A row without product is the employee's monthly total; a quantity needs a product. Employees must be in the manager's areas (global sees all); months in the future are refused. `GET /employee-sales` (filters) and `GET /employee-sales/imports` (history).
- Open: XLSX is not parsed (no approved library; the screen/phone sends rows or CSV text); permission codes `forecast.view/manage`, `employee_sales.manage` not seeded; an employee with no area can be uploaded for only by a global manager.

## AXILR-96 — Offline sync endpoints and reports (partly: see Open)
- Sync (any signed-in user): `GET /sync/head`, `GET /sync/changes?since=N&entities=a,b&take=` returns pointers (entity, id, upsert/delete, seq) — the newest entry of each changed row, oldest first, with `nextSeq`, `hasMore`, `head`; the phone then reads the rows through the normal endpoints. A phone whose `since` is beyond the head (database restored) is told to restart from the head. Entities are those the DB triggers track (doctor, pharmacy, product, product_line, weekly_plan, deck_version, delivery_assignment).
- `POST /sync/push` (1-50 operations `{clientId, kind, payload}`): each is run once per client id; a retry returns the stored first result (`replayed: true`); an id used by another user or kind is 409; only successes are remembered, so an error can be fixed and sent again with the same id. Kinds: `doctor_request.raise`, `reminder.add`, `joint_visit.request`, `visit.ratings` (`{visitId, items}`), `master_data.suggest`, `pharmacy_stock.record` (`GET /sync/kinds`). Each runs the same service as its own endpoint (same permission and scope checks); the module of the kind must be on.
- Conflict rule (assumption to confirm): what the rep made on the phone is kept as made and never overwritten by the server; a later server-side change to the same record reaches the phone through pull so both versions can be shown.
- Reports (`reports.view`, module `reports`, scoped to the manager's areas; `format=csv` downloads, UTF-8 with BOM, formula-like text prefixed with an apostrophe): `/reports/sales?groupBy=month|area|product&from&to` (delivered orders, date of the delivered status), `/reports/visits`, `/reports/flagged-checkins`, `/reports/not-visited?type=doctor|pharmacy&days=`, `/reports/stock?expiringInDays=`. Targets, marketing ROI and the SMS report keep their own endpoints.
- Open: XLSX export (no approved library; CSV only); delivery-rep, tele-sales and supervisor-specific reports; a sync pull for the whole data set (rows) is not served in one call; sequence numbers can commit out of order under heavy concurrent writes, so a phone should re-pull from a slightly older number now and then; permission code `reports.view` not seeded.

## AXILR-132 — Rep order/return on behalf, with audit (gaps G4/G10)
- Ordering and returning for a pharmacy by staff already worked (`orders.place_for_pharmacy`, pharmacy in the caller's areas; return `pharmacyId` for staff with act-for rights); prices are always recalculated on the server from the catalogue and pricing rules.
- New: every order placed by staff for a pharmacy writes an audit row `order.place_on_behalf` in the same transaction as the order (actor = the rep, `on_behalf_of_user_id` = the pharmacy's own account, details: pharmacy, payment, net, lines, points, IP). Returns made by staff write `return.submit_on_behalf` (the pharmacy's own return stays `return.submit`). A replay of the same client order id writes nothing more. The audit record/entry now carry `OnBehalfOfUserId`.
- `GET /desk/on-behalf?from&to&actorId&pharmacyId&skip&take` (permission `orders.desk`, module orders) lists the on-behalf actions with actor name, pharmacy and details, limited to the caller's areas.
- Open: return audit has no return id (the store creates the id); pharmacies without an app account have `on_behalf_of_user_id` empty (the pharmacy is still in the details).

## AXILR-137 — Plan options by road distance, three-week view, copy week (gap G6)
- `POST /plans/mine/{weekStart}/options` (perm `plans.edit`, module weekly_plans; body optional: `perDay`, `workDays` ISO 1-7, `doctorIds`, `includePharmacies`, `startTime` HH:mm, `slotMinutes`): builds three options from the rep's assigned doctors (and linked pharmacies) that have a map position, ordered shortest total road distance first: nearest-stop route from the farthest place, the same from the central place, and an area sweep. Each option returns total and per-day metres, visits outside the doctor's usual days/hours (with an automatic reason so it can be saved) and `content` that can be sent as-is to `PUT /plans/mine/{weekStart}`. Places without a position and places that do not fit the week are listed in `skipped`. Default field days are Sunday-Thursday, 8 visits a day, 09:00 start, 45 minutes a visit; times are moved into a doctor's visit window.
- Road distances: `IRoadDistanceProvider`. `Maps:Provider` = `none` (default) or `google` with `Maps:ApiKey` (per-company configuration, no new package; Distance Matrix in blocks of 10x10). Without a provider, on any failure, or for a pair Google cannot route, the distance is the straight line x 1.4 and `distanceSource` says `straight_line_estimate`.
- `GET /plans/mine/overview?weekStart=` three consecutive weeks (default: this week) each with the rep's plan or null.
- `POST /plans/mine/{weekStart}/copy-from/{sourceWeekStart}` copies a plan into another week as a draft (visits shift by whole weeks); visits whose doctor is no longer assigned, pharmacy no longer linked, or that now fall outside the doctor's hours without a reason are left out and listed in `skipped`. A sent or approved target is locked (409).
- Manager-edit notification: already in place from AXILR-88 (`plan.approved_changes` to the rep when a manager approves with changes); no new code.
- Open: day assignment does not use a doctor's allowed weekdays beyond flagging; the three-week window starts at this week (not last week); Google key is read from the configuration file, not the settings table.

## AXILR-151 — API container image, runtime config and deployment guide (partly verified)
- Added: `Dockerfile` (multi-stage, .NET SDK/aspnet images as build arguments with `10.0` defaults, non-root user, port 8080, volume for uploaded files), `.dockerignore`, `deploy/docker-compose.example.yml` (PostgreSQL 18 + the axil-rep-db runner + the API, in that order), `deploy/env.example` (one env file per company) and `docs/DEPLOYMENT.md` (build, start, every setting as an environment variable, health, first administrator, upgrade, operating notes).
- Health: `GET /health/live` (process only), `GET /health/ready` (database reachable and migrated; 503 with `database_unreachable` / `database_not_migrated`), `GET /health` kept.
- `Hosting:TrustForwardedHeaders=true` makes the API use `X-Forwarded-For`/`-Proto` from a reverse proxy (audit IP and rate limits); off by default.
- Verified: the published API (`dotnet publish`) started with only environment variables against (a) the migrated scratch database: live 200, ready 200; (b) an empty database: ready 503 `database_not_migrated`; (c) an unreachable database: ready 503 `database_unreachable`; and refuses to start without `Auth:JwtKey`. One new automated test; full suite 769 passing.
- NOT verified: `docker build` and `docker compose up` (no Docker daemon on this machine), PostgreSQL 18, the db-runner image (AXILR-152 is itself unverified), the compose healthcheck. The task is left In Review in Plane for that reason; the acceptance "image starts against an empty database" needs one run on a machine with Docker.
- Open: base image tags are floating `10.0` until pinned; the first-administrator password hash has no helper yet (guide explains the workaround); VAPID and cloud storage settings are added by their tasks; CORS is not configured (put the web app and API behind one proxy host).

## AXILR-146 — Web push (VAPID) for pharmacy web and dashboard (gap G11)
- Browser subscriptions are stored as device tokens (platform `web`, token = the subscription JSON), so no database change. `PUT /devices` validates them when the token is JSON: web push must be on, the address must be https on an allowed push service (host allow-list, no IP addresses; protects the server from being pointed at internal addresses), keys must be a 65-byte P-256 point and a 16-byte secret. Plain FCM web tokens still register as before. `GET /devices/web-push/public-key` (signed in) gives the browser the company's public key.
- Sending: `WebPushSender` behind `IPushSender`, with `RoutingPushSender` choosing it for browser subscriptions and the configured provider (log/FCM) for everything else. Encryption (RFC 8291, aes128gcm) and the VAPID token (RFC 8292, ES256) use .NET's own cryptography; no package. A 404/410 from the push service removes the subscription; other failures keep it and count as failed pushes.
- Per-company settings `Push:WebPush:PublicKey/PrivateKey/Subject/AllowedHosts` (env `Push__WebPush__...`); both keys or neither; a bad key stops startup. `dotnet AxilRep.Api.dll --generate-vapid-keys` prints a new pair. Documented in `docs/DEPLOYMENT.md`, `deploy/env.example`, compose example.
- Tests (28 new): the encrypted body matches the RFC 8291 example byte for byte; VAPID token signature verified with the public key; subscription validation (including look-alike hosts); sender with a fake push service (201, 404/410, 429, 500, network error, blocked address); routing; DI on/off; endpoints on/off.
- NOT verified: delivery to a real browser push service (no network from here, no browser). The RFC example proves the encryption format; a real subscription from the web app (AXILR-147) should be tried once.
- Open: the default allowed hosts cover Chrome/Edge (fcm.googleapis.com), Firefox, Safari and Windows push; others (for example Samsung) must be added in settings; a notification's link/deep-link is not carried (title and body only).

## AXILR-156 - Print export (print-ready HTML)

- `Application/Print`: `PrintDocuments` (pure renderer) and `PrintService` (access checks, company name/logo/colour from branding).
- Pages: order print (invoice style, pre-order part on its own page), picking slip (batches first expiry first, SHORT marker, tick box, signature lines), report print.
- A4 `@page`, `dir="rtl"` for Arabic, EN/AR labels, every value HTML-encoded, no script, logo only if https or site-relative, colour validated, CSP `default-src 'none'` header.
- Endpoints: `GET /orders/{id}/print`, `GET /desk/orders/{id}/print`, `GET /fulfilment/orders/{id}/print` (all `?lang=ar|en`), and `format=html` (+`lang`) on the five reports.
- Not done: server-side PDF. A PDF with correct Arabic shaping needs a library that is not approved; the browser's print-to-PDF of these pages covers it meanwhile.
- Tests: `PrintDocumentsTests` (11). Full suite 808 passing.

## AXILR-125 - File storage service with retention
- `POST /files` (multipart: `kind`, one `file`; any signed-in user) stores the bytes through `IFileBlobStore` (local disk under `Files:Root`, no new packages) and records the file in `stored_file` (AXILR-124). `GET /files/{id}` returns the record, `GET /files/{id}/content` the bytes (`nosniff`, CSP `default-src 'none'; sandbox`).
- A file is uploaded under its uploader (owner id = uploader) and then linked by the feature that uses it (expense receipt, invoice, deck version, visit photo ...), which already checks the file is unused.
- Kinds: `expense_receipt`, `marketing_receipt`, `supplier_invoice`, `deck_version`, `visit_photo`, `visit_voice`, `delivery_pod`. Accepted types: JPEG, PNG, WebP, PDF, common audio, PPTX (never SVG or HTML). Limit `Files:MaxBytes` (10 MB default).
- Read access: the uploader, or the holders of the permission of that kind (expenses.approve, points.manage, pharmacy_stock.view / field.manage, fulfilment.manage / orders.desk ...); decks are readable by any signed-in user. Not scoped by area yet.
- Retention: expiry = created + `retention.files_years` (default 2). `FileRetentionWorker` (every `Files:RetentionIntervalMinutes`, default 360, 0 = off) removes the stored object past expiry and sets `purged_at`; the row stays.
- Not done: S3-compatible adapter (only `local`); virus scan; area scoping of reads.
- Tests: `FileStorageTests` (20, incl. a real-DB store test). Full suite 828 passing.
