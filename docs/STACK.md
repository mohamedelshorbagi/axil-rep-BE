# Stack — axil-rep-BE

Status date: 2026-12-03. Versions in the pinned-packages table were read from NuGet on 2026-12-03 and built and tested with the .NET SDK 10.0.115.

## Technology table
| Item | Choice | Version / status |
|---|---|---|
| Framework | ASP.NET Core 10 on .NET 10 (LTS) | supported until 14 Nov 2028 (verified); exact patch pinned at scaffold (support page showed 10.0.15 on 10 Nov 2026) |
| Language | C# | version follows the .NET 10 SDK |
| Database | PostgreSQL | 18 (see axil-rep-DB) |
| Data access | EF Core 10 with Npgsql provider, no migrations | decided (D1); package versions pinned at scaffold |
| Authentication | ASP.NET Core Identity + JWT + refresh tokens | decided (D3) |
| SMS | ISmsSender interface, per-company provider | decided (D4); provider not chosen |
| Push | FCM through a notification sender interface | decided (defaults accepted 2026-12-03) |
| Background jobs (point expiry, retries) | Hangfire with PostgreSQL storage | decided 2026-12-02; added by the first task that needs a job (not in AXILR-42) |
| Tests | xUnit + Testcontainers for PostgreSQL | decided (defaults accepted 2026-12-03) |
| API contract | OpenAPI, browsable with Swagger UI at `/swagger` | decided (defaults accepted 2026-12-03); Swagger UI approved 2026-12-12 |
| Packaging | Container image | decided in principle (D2) |
| CI | GitHub Actions: build and test on every PR | deferred by the owner; GitHub CI comes later |

The BE never runs schema changes. If a feature needs a table or column, the matching axil-rep-DB task must be merged first.

## Decisions approved by the project owner (2026-12-02)
| # | Decision | Applies to |
|---|---|---|
| D1 | The SQL in axil-rep-DB is the single source of truth for the schema; migrations are plain SQL run by Flyway. The BE uses EF Core only to map and query tables and has NO EF migrations. | DB, BE |
| D2 | Each company deploys into its own cloud or on-premises. We ship container images and a deployment guide; nothing is tied to one cloud vendor. | all |
| D3 | Auth is ASP.NET Core Identity with JWT access tokens and rotating refresh tokens. Roles and scopes travel as claims. Pharmacies sign in by phone number; the first password is set through an SMS link. | BE, FE, Mobile, Mobile-ph |
| D4 | SMS goes through an ISmsSender interface; provider and credentials are per-company configuration. One real adapter plus a log-only development stub. The first provider is NOT chosen yet. | BE |
| D5 | Maps use Google Maps with an API key supplied per company in configuration. | FE, Mobile, Mobile-ph |
| D6 | Flutter apps use Bloc for state, Drift (SQLite) for local storage and FCM for push. | Mobile, Mobile-ph |
| D7 | The Angular apps use PrimeNG. English and Arabic with RTL are required. | FE |

## Defaults accepted
On 2026-12-03 the project owner accepted every item Claude had proposed. GitHub CI is deferred: no workflow files are added until the owner asks. Still open: the first SMS provider, the background job library (BE), and exact package versions, which the scaffold task pins.

## Pinned packages (AXILR-42)
| Package | Version | Used in |
|---|---|---|
| Npgsql.EntityFrameworkCore.PostgreSQL | 10.0.4 | Infrastructure (EF Core 10 mapping, no migrations) |
| Microsoft.AspNetCore.Authentication.JwtBearer | 10.0.15 | Api |
| Microsoft.AspNetCore.OpenApi | 10.0.15 | Api |
| Microsoft.AspNetCore.Mvc.Testing | 10.0.15 | tests |
| Swashbuckle.AspNetCore.SwaggerUI | 11.0.1 | Api (Swagger UI page over the built-in OpenAPI document; approved by the owner on 2026-12-12) |
| FirebaseAdmin | 3.7.1 | Infrastructure (FCM push adapter; approved by the owner on 2026-12-04) |
| ClosedXML | 0.105.1 | Infrastructure (.xlsx export of reports; MIT; approved by the owner on 2026-12-28) |
| Npgsql | 10.0.4 | tests (raw SQL fixtures) |
| xunit 2.9.3, xunit.runner.visualstudio 3.1.4, Microsoft.NET.Test.Sdk 17.14.1, coverlet.collector 6.0.4 | as listed | tests |

NuGet's newest releases (11.0.0) target .NET 11, so the .NET 10 packages use the latest 10.x. Password hashing uses ASP.NET Core Identity's `PasswordHasher` from the shared framework (no extra package). Tables are the SQL-first ones from axil-rep-DB, so the full Identity user store is not used.

## Version policy
- "Verified" means checked against the package registry or the vendor's support page on 2026-12-02.
- NuGet versions are recorded above. Hangfire is not added yet; pin it when the first job task adds it.
- Never copy a version from memory.

## Verification commands
- `dotnet build` from the repo root.
- `dotnet test tests/AxilRep.Tests` (real-database tests are skipped unless AXILR_TEST_DB is set; see docs/TESTING.md).
Never claim a check passed unless it was run.

## Push configuration
`Push:Provider` = `log` (default stub) or `fcm`. For `fcm` set `Push:Fcm:CredentialsPath` (service-account JSON file) or `Push:Fcm:CredentialsJson`, per company, from the deployment's secrets. Never commit credentials.
