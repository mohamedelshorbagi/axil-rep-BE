# Testing — axil-rep-BE

## Required for this repository
unit tests for every business rule, integration tests against a real PostgreSQL instance for stock concurrency, idempotent sync and authorisation (403 for out-of-scope data), and contract tests for the published API.

## Commands
- Build: `dotnet build` (from the repo root, solution AxilRep.slnx).
- Run the API: `ASPNETCORE_URLS=http://127.0.0.1:5094 dotnet run --project src/Api --no-launch-profile`, then `GET /health` returns `{"status":"ok"}`.
- Tests: `dotnet test tests/AxilRep.Tests`. Without a database, 37 tests run and 4 real-database tests are reported as skipped.
- Real-database tests: start a throwaway PostgreSQL with the axil-rep-DB schema (needs a non-root user):
  `AXIL_DB_REPO=/path/to/axil-rep-DB PGBIN=/usr/lib/postgresql/16/bin tests/pg_scratch.sh start`, then
  `AXILR_TEST_DB="Host=127.0.0.1;Port=54330;Database=axil_test;Username=postgres" dotnet test tests/AxilRep.Tests`, then `tests/pg_scratch.sh stop`.
- Testcontainers is not used yet because no container runtime was available where the tests were written.

## Rules
- Run the relevant checks before every commit; record real results in the PR and in PROGRESS.md.
- Never write "passed" for a check that was not executed; say "not run" and why. While the project is not scaffolded, there is nothing to run and that must be stated.
- Tests accompany behaviour: every acceptance criterion in the Plane task needs at least one test or an explicit manual verification note.
- Business rules from CLAUDE.md (price order, special discount, points, stock, GPS thresholds) must have tests where this repo implements them.
- Re-run tests after resolving merge conflicts.
- Bugs get a regression test.
