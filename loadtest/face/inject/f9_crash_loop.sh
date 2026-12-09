#!/usr/bin/env bash
# F9: crash loop. SIGKILL the worker every EVERY seconds for FOR seconds; compose restarts it each time. NOT RUN.
#   EVERY=20 FOR=300 FROM=60 ./f9_crash_loop.sh
source "$(dirname "$0")/env.sh"
sleep "${FROM:-60}"
end=$(( $(date +%s) + ${FOR:-300} ))
while [ "$(date +%s)" -lt "$end" ]; do docker kill "$WORKER_CONTAINER" >/dev/null 2>&1 && stamp "killed"; sleep "${EVERY:-20}"; done
stamp "loop ended: with MaxAttempts a row that was Running at every kill must end Error (not stay Queued forever); check verify.sql 1, 3, 9"
