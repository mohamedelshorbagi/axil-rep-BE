# Architecture — axil-rep-BE

Status: baseline architecture from the approved decisions. The folder layout below exists in the repo since the AXILR-42 scaffold (part 1).

## Style and responsibilities
Layered service. Business rules live in Domain/Application and are covered by unit tests: the price engine, the order state machine, stock reservation/deduction and point accrual/expiry. Stock reservation and dispatch must be transactional so concurrent requests can never oversell or deduct twice. Mutating endpoints that the field app can replay offline must be idempotent via client-generated IDs. Notification, SMS and push providers sit behind interfaces so each company can use its own. Per-company values (branding, thresholds, rates, credentials) come from configuration/environment, never from code.

## Folder structure
```text
AxilRep.slnx
src/Api             endpoints, JWT, permission policies, rate limit, OpenAPI
src/Application     use cases, pricing engine, order state machine, validators
src/Domain          entities, value objects, domain rules (no framework deps)
src/Infrastructure  data access, SMS/push gateways, file storage, jobs
tests/AxilRep.Tests unit, API and real-database tests
```

## Component boundaries and integration points
Exposes the REST API consumed by axil-rep-FE, axil-rep-Mobile and axil-rep-Mobile-ph. Uses the PostgreSQL schema owned by axil-rep-DB: schema changes are made in axil-rep-DB first, and BE depends on the matching DB task being merged. Publishes the API contract (OpenAPI) that clients build against. Calls external SMS and push providers (provider per company, to be confirmed).

## Data flow
Client action, then BE API (authorisation, validation, business rules), then PostgreSQL. Notifications flow from BE events to push/SMS providers and back into in-app inboxes. Offline clients queue changes and replay them with client-generated IDs.

## Business rules that shape this repo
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

## Architectural decisions recorded so far
1. Five separate repositories, one Plane project; the two mobile apps stay separate (field app vs pharmacy app).
2. One product deployed separately per company with its own database and store apps (white-label); everything company-specific is configuration.
3. The pharmacy is available on mobile and web; Angular serves all management personas, driven by roles and permissions.
4. The BE recalculates all prices; the DB enforces integrity; clients never own business totals.
5. Decided 2026-12-02 (details in STACK.md D1-D7): SQL-first schema owned by axil-rep-DB with Flyway; ASP.NET Core Identity + JWT with refresh tokens; EF Core for mapping only; Bloc + Drift + FCM on Flutter; PrimeNG on Angular; Google Maps with a per-company key; customer-owned hosting with container images; SMS behind a provider interface.
6. Decided 2026-12-03: hosting is Cloud, one deployment per company; SMS is a separate service (ISmsSender, provider chosen by Sms:Provider in configuration, default `log`), every message stored in its own sms_messages table (SmsMessage entity). Launch date 18/12/2026.
7. Still undecided: first SMS provider, background job library, CI details, exact package versions (pinned by the scaffold task) and GitHub CI (deferred). Do not decide these inside a feature task.
8. Notifications (AXILR-94): `NotificationService` writes the in-app notification, pushes to the user's devices through `IPushSender` (log-only stub by default, `Push:Provider`) and, when asked, sends SMS through the separate `SmsService`. SMS rows live only in `sms_messages`. Failed SMS are retried by a background worker and can be resent by hand.
9. Admin and audit (AXILR-46): `AdminService` holds the rules for users, roles and scopes; `IAdminStore` persists them. Each mutating store method takes an `AuditRecord` and saves it with the change in one `SaveChanges`, so a change never exists without its audit row. The audit log is append-only in the database. Module switches go through `CompanyConfigService`, which passes an audit record to the store. Endpoint groups use the `perm:<code>` policies; feature endpoints can add `.RequireModule("code")` so a disabled module returns 404.
10. Pricing and master data (AXILR-53): `PricingService` owns the five pricing/loyalty rules (`pricing_rule` table, fixed keys) and exposes `GetSnapshotAsync` for order pricing, read fresh each call so an edit applies to the next order. `MasterDataService` serves five lookup lists through one generic store (`IMasterDataStore`, `MasterList` enum) with per-list rules; rows that are referenced cannot be deleted (FK violation becomes 409) and are deactivated instead. Both write their audit row in the same `SaveChanges`.
11. Catalog (AXILR-51): `CatalogService` owns product rules and derives the pre-order flag from the manual override and `IStockAvailability`. The stock port is the seam for the inventory service (E5): implement it there and register it in place of `NoStockAvailability`; nothing in the catalog changes. Availability by hand has its own permission so the warehouse can use it without being able to edit prices.
12. Registration (AXILR-56): `RegistrationService` owns the rules and the store owns the transaction. The public endpoints are anonymous, so they are rate limited per IP, validate every field, and sniff file types from bytes. Accept is one database transaction (pharmacy, account, role, scope, documents, request status, audit) so a half-created pharmacy cannot exist; the SMS is sent after the commit because a lost SMS must not roll back a decision, and the reviewer can resend the link from the user screen. The row classes have no navigation properties, so inserts that depend on each other are saved in separate steps inside the transaction. Documents go through `IDocumentStorage` (local disk now) so the cloud store of AXILR-125 replaces it without touching the service.
13. Orders (AXILR-60): `PriceEngine` is a pure static class and the only place a total is calculated, so every rule has a unit test and the cart quote and the placed order cannot disagree. `OrderService` plans the order first (who orders, which products, what is in stock, price) and only then saves, in one transaction (orders, lines, first history row). The stock and points sides are behind `IStockReservation` and `IPointsBalance` so the inventory service (AXILR-72) and the points ledger (AXILR-118) plug in without changing the service; the reservation must become part of the placement transaction when inventory exists, to meet the no-oversell rule. Placement is idempotent through the client-generated order id, which becomes the main order's primary key.
