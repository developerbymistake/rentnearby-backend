# Shared settings of the injection scripts. STAGING HOST ONLY (Linux, docker compose, root or docker group). NOT RUN, never tested.
# Edit the names to the staging host. Never source this on a production host.
export COMPOSE_FILES="-f docker-compose.yml -f loadtest/face/config/docker-compose.face-load.override.yml"
export WORKER_CONTAINER="${WORKER_CONTAINER:-rentnearby_face_worker}"
export REDIS_CONTAINER="${REDIS_CONTAINER:-rentnearby_redis}"
export PG_CONTAINER="${PG_CONTAINER:-rentnearby_postgres}"
export STAGING_DB="${STAGING_DB:?set STAGING_DB (psql connection string of STAGING)}"
case "$STAGING_DB" in *prod*) echo "STAGING_DB looks like production. Stop."; exit 2;; esac
stamp() { echo "[$(date -u +%H:%M:%S)] $*"; }
