# Deploying the API (one company)

Each company runs its own copy: its own PostgreSQL database, its own API container, its own settings. The image is the same for everybody; **everything that differs comes from environment variables.** Hosting is cloud (decision 2026-12-03); nothing is tied to one cloud vendor.

## What you need
- The image `axil-rep-be` (built from this repository's `Dockerfile`) and `axil-rep-db` (the migration runner, built from the axil-rep-DB repository, see its `docs/UPGRADE.md`).
- PostgreSQL 18 (an empty database and a user who owns it).
- A place for uploaded documents that survives restarts (a volume mounted on `/var/lib/axil-rep/files`).
- A reverse proxy with TLS in front of port 8080.

## Build
```
docker build -t axil-rep-be .
# optional: pin the .NET images
docker build --build-arg DOTNET_SDK_IMAGE=<sdk image> --build-arg DOTNET_RUNTIME_IMAGE=<aspnet image> -t axil-rep-be .
```
The image runs as a non-root user and listens on `8080`.

## Start (new company)
1. Copy `deploy/env.example` to `.env` and fill it in.
2. Run the database runner once: it applies the migrations, loads the seed data, and creates the first administrator while the database has no user.
3. Start the API. `deploy/docker-compose.example.yml` does all three in order for a single machine: `docker compose -f deploy/docker-compose.example.yml --env-file .env up -d`.

The API refuses to start without `ConnectionStrings__Default` and a `JWT_KEY` of at least 32 characters, and says which one is missing.

## Settings (environment variables)
A section and key are joined with a double underscore (`Auth__JwtKey`).

| Variable | Meaning | Default |
|---|---|---|
| `ConnectionStrings__Default` | PostgreSQL connection string for this company | none (required) |
| `Auth__JwtKey` | secret that signs login tokens, 32+ characters | none (required) |
| `Auth__Issuer`, `Auth__Audience` | token issuer and audience | `axil-rep` |
| `Auth__AccessTokenMinutes`, `Auth__RefreshTokenDays` | token lifetimes | 15, 30 |
| `Auth__PasswordLinkHours` | life of the set/reset password link (single use) | 24 |
| `Auth__MinPasswordLength`, `Auth__LoginRateLimitPerMinute` | password and login limits | 8, 10 |
| `Auth__PublicBaseUrl` | web address used in password links | `http://localhost:4200` |
| `Sms__Provider` | `log` (log only). A real provider is added behind the same setting | `log` |
| `Sms__MaxAttempts`, `Sms__RetryIntervalSeconds` | SMS retries (0 seconds turns the background retry off) | 3, 60 |
| `Push__Provider` | `log` or `fcm` | `log` |
| `Push__Fcm__CredentialsJson` or `Push__Fcm__CredentialsPath` | Firebase service account (with `fcm`) | none |
| `Maps__Provider`, `Maps__ApiKey` | `none` or `google` with the company's Google Maps key (Distance Matrix API) | `none` |
| `Storage__Root` | folder for uploaded documents | `/var/lib/axil-rep/files` |
| `Registration__MaxFileBytes`, `Registration__RateLimitPerHour` | registration upload size and public rate limit | 5 MB, 20 |
| `Hosting__TrustForwardedHeaders` | `true` when a reverse proxy sets `X-Forwarded-For`/`-Proto`; the audit log and rate limits then see the real client address | `false` |
| `ASPNETCORE_URLS` | listen address inside the container | `http://+:8080` |

Not yet available: web push (VAPID keys) and cloud file storage; they arrive with their tasks and will be added to this table.

## Health
- `GET /health/live`: the process is up (restart the container if it fails). Never touches the database.
- `GET /health/ready`: the database answers and has been migrated; `503` with `database_unreachable` or `database_not_migrated` otherwise (stop sending traffic).
- `GET /health`: kept for older checks, same as live.

## First administrator
The runner needs `ADMIN_PASSWORD_HASH`, a hash made by the API's own password hasher (ASP.NET Core Identity). A plain password is never accepted. How the hash is produced for a new company is an open item (see the question list in `docs/PROGRESS.md`); until a helper exists, an operator can generate one with a small throw-away console project that references the Infrastructure assembly and calls `IdentityPasswordHasher`.

## Upgrade
1. Back up the database.
2. Run the new `axil-rep-db` image (migrations are applied in order, never edited).
3. Start the new `axil-rep-be` image; `/health/ready` turns green when it is serving.
The API and database versions move together: run the database runner first.

## Operating notes
- Uploaded documents are on the volume mounted at `/var/lib/axil-rep/files`. Back it up with the database. Cloud object storage replaces it later (AXILR-125).
- Logs go to the container's standard output.
- Secrets (`JWT_KEY`, database password, FCM and Maps keys) come from the platform's secret store or an env file with restricted rights, never from the image or the repository.
- There is no on-premises packaging.

## What was verified
See the AXILR-151 section of `docs/PROGRESS.md`.
