# Load tests: Simple Plans and Events (k6)

Written 2026-12-02. NOTHING here has been run. No agent runs these scripts; the owner (or the main session on his word) runs them against STAGING only. Results go into `Backend/SCALE_RUNBOOK.md` (results table) and `F:/Dhasu/Buddy_resume/trip_simple/gate/load_results.md`. Until then every number in the design is a target, not a result.

Never point any of this at production: the seed creates users with fake phone numbers and the scripts write plans, requests and messages.

## What is here

| File | Scenario | Pass (03 section 13, ARCHITECTURE section 6) |
|---|---|---|
| `s1_browse.js` | S1 steady browse, 20,000 users, 30 min | feed and page p95 < 60 ms, p99 < 150 ms, errors < 0.1% |
| `s2_feed_storm.js` | S2 2,000 feed first pages per second, 5 min | feed p95 < 100 ms, p99 < 250 ms |
| `s3_sockets.js` | S3 20,000 sockets (ONE per user), 20 min idle | no drops; API memory < 10 GB (host) |
| `s4_chat.js` | S4 100 chat messages per second | send p95 < 120 ms |
| `s5_limit_race.js` | S5 10 parallel creates per user | zero users above their limit, zero 5xx |
| `s6_seat_race.js` | S6 parallel accepts on 6-seat plans | zero outings above seats |
| `s7_friend_spam.js` | S7 friend request flood | refused with 429, nobody above the daily number |
| `s8_restart.js` | S8 restart the API under load | connect rate < 1,500 per second; back under S1 thresholds within 90 s |
| `s9_redis_down.js` | S9 Redis stopped for 2 min | no 5xx beyond the first second; feed p95 < 250 ms |
| `s10_soak.js` | S10 S1 for 4 h | memory growth < 10%, no pool or lock timeouts |
| `s11_hot_outing.js` | S11 thousands ask to join one plan | at most 50 Waiting; no 5xx |
| `s12_mass_push_redis_down.js` | S12 everybody opens the app with Redis stopped | writes still refuse a flood |
| `s13_places_watchers.js` | S13 40 place saves with watchers | at most 1 `places` hint per 5 s |
| `item_limits.js` | free limits 4 plans / 2 events, replay, delete frees a slot | no overshoot |
| `taxi_stay_dates.js` | taxi and stay on dates | rules answered as designed, no 5xx |
| `friends_requests_chat.js` | friend request, accept, friend join, chat | no second row for one pair; send p95 < 120 ms |
| `lib/common.js`, `lib/flows.js`, `lib/signalr.js` | helpers (HTTP, API flows, SignalR over a raw WebSocket) | |
| `seed/seed.sql` | users, sessions, profiles, public plans and events, friend links | |
| `tools/MintTokens` | offline token minter (console project, not in `RentNearBy.sln`, never referenced by the API) | |

A miss on S1, S3 or S8 opens work order S-OUT (multi-instance). A miss on S2 opens S-CACHE. Neither is waved through.

## Staging

API 8 vCPU / 16 GB, Postgres 8 vCPU / 32 GB with PostGIS, Redis 2 GB with `maxmemory-policy noeviction`, RabbitMQ, all hosted services running, FCM pointed at a fake sender. Traefik with `F:/Dhasu/Buddy_resume/trip_simple/build/traefik_outing_limits.yml` (for the capacity scenarios raise its per-address numbers for the load generator's addresses, or run the generators from many addresses: the edge wall is per address and would otherwise be the first thing measured). Host limits as in `SCALE_RUNBOOK.md`.

The load generator itself needs `ulimit -n` above the socket count and more than one source address for S3 / S8 (28,232 source ports per address pair by default).

## 1. Seed

```
psql "$STAGING_DB" -v users=250000 -v plans=100000 -v events=20000 -v city_keys="'{210000001,210000002,210000003}'" -f seed/seed.sql
```

`city_keys` must be LIVE Atlas city keys of the staging catalog (`GET /api/v1/trips/cities`). Users 1..120,000 own the seeded plans and events; the scripts that need users with no outing start at `FROM` 150,000 and above (each script names its default), so seed at least 250,000 users. Clean up: `psql "$STAGING_DB" -v cleanup=1 -f seed/seed.sql`.

The file was written against the EF model before the migration existed. An INSERT that fails on a new NOT NULL column means the column list needs that column: fix the list, never relax a constraint.

## 2. Tokens (offline, staging key only)

The API has no route that issues a token without a login (test `NoTestIssuerRouteTests`). Tokens for the seeded users are minted by the console tool with the STAGING `Jwt:Key`; staging and production keys differ, so these tokens are worthless on production.

```
set LOADTEST_JWT_KEY=<staging Jwt:Key>          (PowerShell: $env:LOADTEST_JWT_KEY = "...")
dotnet run --project loadtest/outings/tools/MintTokens -- --users 250000 --out loadtest/outings/tokens.json
```

`tokens.json` holds bearer tokens: it is never committed (delete it after the run) and never copied to a production machine. User and session ids are `md5('lt-user-N')` / `md5('lt-session-N')`, the same in `seed.sql` and in the tool.

## 3. Run

```
k6 run -e BASE_URL=https://staging.example -e TOKENS=../tokens.json -e CITY_KEYS=210000001,210000002,210000003 s1_browse.js
```

Common variables: `BASE_URL`, `TOKENS` (path relative to `lib/`), `CITY_KEYS`, `USERS`, `HOLD`, `RAMP`, `FROM` (first seeded user a write script uses). Start small (`-e USERS=200 -e HOLD=2m`) to prove the script and the seed, then the full size.

Order: `item_limits.js`, `friends_requests_chat.js`, `taxi_stay_dates.js` (correctness under light load) -> S5, S6, S7, S11, S13 (races and walls) -> S2, S4 -> S1 -> S3 -> S8 (with S1 running; restart the API container at minute 3) -> S9 and S12 (stop Redis by hand: `docker stop <redis>`, start it again after 2 minutes) -> S10.

Operator steps that a script cannot do: S8 kill and restart the API; S9 / S12 stop and start Redis; `taxi_stay_dates.js` needs the Trip bookings switch on and at least one approved stay and taxi in the seeded cities.

## 4. What to read

- k6 summary: the thresholds of each script; `server_errors` and `limit_overshoot` must be 0 (S9 / S12 allow the first second).
- API log: one `edge.stats` line a minute (sockets, breaker state, lock timeouts, local limit answers, session cache hits and misses); events 7203 (breaker), 7204 (lock timeout), 7207 (sockets high), 7208 (local limit fallback).
- Postgres: `SELECT application_name, state, count(*) FROM pg_stat_activity GROUP BY 1, 2;` (request pool under 100, `rnb-jobs` under 20), `pg_stat_statements` for the feed and page statements, no `Seq Scan` on `Trips`.
- Host: API memory and CPU, proxy socket count (`ss -s`), Redis `INFO memory`.

## 5. Record

Add one row per scenario to the results table of `Backend/SCALE_RUNBOOK.md` (date, machine and data size, target, measured, pass) and the k6 summaries to `F:/Dhasu/Buddy_resume/trip_simple/gate/load_results.md`.
