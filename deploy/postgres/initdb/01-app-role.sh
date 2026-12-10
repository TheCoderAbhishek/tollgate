#!/bin/sh
# Runs once, when the database volume is first created. Creates the role the gateway connects as. The maintenance step
# ("tollgate migrate", run as the owner) then grants it CRUD on the policy tables and only SELECT and INSERT on the
# ledger, guardrail events, audit events and benchmark runs.
set -eu
: "${TOLLGATE_APP_PASSWORD:?TOLLGATE_APP_PASSWORD is not set}"
psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" -v app_password="$TOLLGATE_APP_PASSWORD" <<'SQL'
CREATE ROLE tollgate_app LOGIN PASSWORD :'app_password';
SQL
