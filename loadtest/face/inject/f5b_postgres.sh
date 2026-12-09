#!/usr/bin/env bash
# F5b: (a) latency on the claim query: toxiproxy between the WORKER and Postgres; (b) a connection squeeze for the app role. NOT RUN, never tested.
# Setup once (staging): run toxiproxy, create proxy `pg` listening on :15432 to the real Postgres, and start the WORKER (only the worker) with
# DB_CONNECTION_STRING pointing at host:15432. The API keeps the direct connection, so non-face routes are the control.
#   LATENCY_MS=1500 FROM=120 SLOW_FOR=180 SQUEEZE_TO=3 SQUEEZE_FOR=120 APP_ROLE=rentnearby ./f5b_postgres.sh
source "$(dirname "$0")/env.sh"
APP_ROLE="${APP_ROLE:?set APP_ROLE (the database role of the app on STAGING)}"
sleep "${FROM:-120}"
stamp "claim latency ${LATENCY_MS:-1500} ms on proxy pg"
toxiproxy-cli toxic add -t latency -a latency="${LATENCY_MS:-1500}" -a jitter=300 pg
sleep "${SLOW_FOR:-180}"
toxiproxy-cli toxic remove -n latency_downstream pg || toxiproxy-cli toxic remove pg
old=$(psql "$STAGING_DB" -At -c "SELECT rolconnlimit FROM pg_roles WHERE rolname='$APP_ROLE'")
stamp "squeeze: role $APP_ROLE connection limit $old -> ${SQUEEZE_TO:-3}"
psql "$STAGING_DB" -c "ALTER ROLE \"$APP_ROLE\" CONNECTION LIMIT ${SQUEEZE_TO:-3}"
sleep "${SQUEEZE_FOR:-120}"
psql "$STAGING_DB" -c "ALTER ROLE \"$APP_ROLE\" CONNECTION LIMIT $old"
stamp "lifted: wait the final deadline, then seed/verify.sql"
