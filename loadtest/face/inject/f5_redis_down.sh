#!/usr/bin/env bash
# F5: stop Redis for 2 minutes (config fault.redis_down_from_seconds .. redis_down_to_seconds), start it again. Start with k6. NOT RUN.
#   FROM=120 FOR=120 ./f5_redis_down.sh
source "$(dirname "$0")/env.sh"
sleep "${FROM:-120}"; stamp "stop redis"; docker stop "$REDIS_CONTAINER"
sleep "${FOR:-120}"; stamp "start redis"; docker start "$REDIS_CONTAINER"
stamp "redis back: face sessions must open again with no restart of anything else"
