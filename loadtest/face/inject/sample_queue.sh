#!/usr/bin/env bash
# Samples the face queue every N seconds while a scenario runs (F1-F5b, F9). Prints: time queued running oldest_queued_s. Keep the output next to the k6 result.
# F2 pass: max(queued) never above Face:QueueMax. NOT RUN.   usage: STAGING_DB=... ./sample_queue.sh [seconds=5] | tee queue_f2.log
source "$(dirname "$0")/env.sh"
every="${1:-5}"
while true; do
  psql "$STAGING_DB" -At -F ' ' -c "SELECT to_char(now() AT TIME ZONE 'utc','HH24:MI:SS'), count(*) FILTER (WHERE \"State\"='Queued'), count(*) FILTER (WHERE \"State\"='Running'), coalesce(max(extract(epoch FROM now()-\"CreatedAt\")) FILTER (WHERE \"State\"='Queued'),0)::int FROM \"FaceChecks\""
  sleep "$every"
done
