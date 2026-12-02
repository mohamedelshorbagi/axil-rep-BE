#!/usr/bin/env bash
# Starts (or stops) a throwaway PostgreSQL on 127.0.0.1:54330 with the axil-rep-DB schema and seed applied,
# for the real-database tests. Must run as a non-root user (PostgreSQL refuses root).
# Usage:  AXIL_DB_REPO=/path/to/axil-rep-DB PGBIN=/usr/lib/postgresql/16/bin tests/pg_scratch.sh start
#         tests/pg_scratch.sh stop
# Then:   AXILR_TEST_DB="Host=127.0.0.1;Port=54330;Database=axil_test;Username=postgres" dotnet test
set -euo pipefail
PGBIN="${PGBIN:-/usr/lib/postgresql/18/bin}"
DATA="${PG_SCRATCH_DIR:-/tmp/axil_pg_scratch}"
PORT=54330
case "${1:-}" in
  start)
    : "${AXIL_DB_REPO:?set AXIL_DB_REPO to a checkout of axil-rep-DB (with the identity schema)}"
    rm -rf "$DATA"; mkdir -p "$DATA"
    "$PGBIN/initdb" -D "$DATA/data" -A trust -U postgres >/dev/null
    "$PGBIN/pg_ctl" -D "$DATA/data" -o "-p $PORT -k $DATA -c listen_addresses=127.0.0.1" -w -l "$DATA/log" start >/dev/null
    PSQL=("$PGBIN/psql" -h 127.0.0.1 -p "$PORT" -U postgres -v ON_ERROR_STOP=1 -q)
    "${PSQL[@]}" -c "CREATE DATABASE axil_test" >/dev/null
    for f in "$AXIL_DB_REPO"/migrations/V*.sql "$AXIL_DB_REPO"/seed/R__*.sql; do "${PSQL[@]}" -d axil_test -f "$f" >/dev/null; done
    echo "ready: Host=127.0.0.1;Port=$PORT;Database=axil_test;Username=postgres" ;;
  stop) "$PGBIN/pg_ctl" -D "$DATA/data" -m immediate stop >/dev/null 2>&1 || true; rm -rf "$DATA" ;;
  *) echo "usage: $0 start|stop"; exit 2 ;;
esac
