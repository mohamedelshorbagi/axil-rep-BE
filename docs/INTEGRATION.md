# Integration — axil-rep-BE

## How this repo connects to the others
Exposes the REST API consumed by axil-rep-FE, axil-rep-Mobile and axil-rep-Mobile-ph. Uses the PostgreSQL schema owned by axil-rep-DB: schema changes are made in axil-rep-DB first, and BE depends on the matching DB task being merged. Publishes the API contract (OpenAPI) that clients build against. Calls external SMS and push providers (provider per company, to be confirmed).

Related repositories: axil-rep-DB (schema), axil-rep-FE, axil-rep-Mobile, axil-rep-Mobile-ph (API clients).

## Rules
- Contracts are owned by the producing repo (DB owns schema, BE owns the API). A consumer task starts only after the producing task is merged to `dev`.
- Cross-repo work is split into one Plane task per repo (each with its own branch and PR). Never edit another repository as part of an ordinary task.
- Breaking a contract requires coordinated tasks in every affected repo before merge; note the order in the task descriptions.
- Per-company deployment: connection addresses, credentials and branding come from environment/configuration, never from source.

## Typical task dependency direction
DB schema task, then BE service task, then FE / Mobile / Mobile-ph screens.
