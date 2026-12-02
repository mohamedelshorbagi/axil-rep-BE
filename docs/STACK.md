# Stack — axil-rep-BE

Status date: 2026-12-02. The repository is empty: nothing is installed or verified yet. No version below may be assumed.

## Approved baseline
.NET / ASP.NET Core with PostgreSQL access. Exact .NET version, ORM/data-access library, auth scheme, background-job library, logging and hosting are NOT yet approved.

## Technology table
| Item | Choice | Version / status |
|---|---|---|
| Framework | ASP.NET Core | version TBD (Phase 2) |
| Language | C# | version TBD |
| Database | PostgreSQL (owned by axil-rep-DB) | version TBD |
| Data access / ORM | not selected | needs approval |
| Authentication | not selected | needs approval |
| Background jobs (point expiry, retries) | not selected | needs approval |
| Test framework | not selected | needs approval |
| Hosting | not selected (GCP was mentioned, not approved) | needs approval |

## Rules
- "TBD" or "needs approval" means NOT approved: do not install, import or reference it.
- Versions are recorded here only after being verified from the actual project files (lock files, SDK/tool output). Never copy a version from memory.
- Every new dependency needs a Plane task or an explicit approval, an entry in this file, and a stated reason.
- Approved dependencies: none yet (the repository has no commits beyond the initial setup).

## Decisions still open (Phase 2 technology selection)
Versions, libraries, test tooling, CI, hosting and auth approach. Hosting on GCP was mentioned in earlier discussion but has not been approved.

## Verification commands
`dotnet build` and `dotnet test` are the standard .NET commands. They only apply once the solution is scaffolded; record the real commands in this file when it is.
