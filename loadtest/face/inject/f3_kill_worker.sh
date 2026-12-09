#!/usr/bin/env bash
# F3: kill ONE worker process, later the whole worker container. Start it at the SAME moment as k6 (times are from now, config fault.*). NOT RUN.
#   KILL1=180 KILL2=360 DOWN_FOR=400 ./f3_kill_worker.sh
# KILL1: SIGKILL of the container process = every claimed Running row is orphaned (a crash, no graceful hand-back). Compose restarts it (restart: unless-stopped).
# KILL2: `stop` with no restart for DOWN_FOR seconds (longer than Face:Worker:StaleRunningSeconds, so the sweeper path is exercised), then start.
source "$(dirname "$0")/env.sh"
sleep "${KILL1:-180}"; stamp "SIGKILL worker (one crash)"; docker kill "$WORKER_CONTAINER"
sleep $(( ${KILL2:-360} - ${KILL1:-180} )); stamp "stop whole worker container"; docker update --restart=no "$WORKER_CONTAINER" >/dev/null; docker stop -t 0 "$WORKER_CONTAINER"
sleep "${DOWN_FOR:-400}"; stamp "start worker container again"; docker update --restart=unless-stopped "$WORKER_CONTAINER" >/dev/null; docker start "$WORKER_CONTAINER"
stamp "done: now wait the final deadline and run seed/verify.sql"
