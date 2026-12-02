# Coding standards — axil-rep-BE

Language/framework style follows the official conventions of the approved stack once its versions are approved (.NET / ASP.NET Core with PostgreSQL access. Exact .NET version, ORM/data-access library, auth scheme, background-job library, logging and hosting are NOT yet approved.). The rules below apply now.

## Naming and structure
- Names describe the business concept (order, pharmacy, batch, visit), using the vocabulary in the Plane tasks and BRD. Same word, same meaning across all five repos (e.g. order states exactly as listed in CLAUDE.md).
- Feature code is grouped by capability, mirroring the Plane epics. Reuse before adding. No dead code, no commented-out code.

## Quality
- Keep functions small and single-purpose; keep business rules out of UI/controllers where the architecture says they belong.
- Handle errors explicitly: return clear, non-leaky error messages; never swallow exceptions; log with context but without personal data or secrets.
- All user-visible text goes through i18n (English and Arabic); never hard-code strings, company names or colours.
- Comments explain why, not what. Public contracts are documented.

## Security and maintainability
- Server-side authorisation on every endpoint by role and scope; validate all input; rate-limit unauthenticated endpoints (pharmacy registration); restrict upload file types and sizes; never return secrets; audit-log administrative changes; no secrets in source control.
- No new dependency without approval (see STACK.md). Pin versions once approved.
- Backward compatibility: do not break an API/contract used by another repo without a coordinated set of Plane tasks.
- Mock and test data must be clearly fake; never real pharmacies, doctors or numbers.
