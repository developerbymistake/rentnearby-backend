# Scale runbook (Trip flow: bulk enquiry, reminders, city covers)

Targets: 10,000 concurrent users, bulk enquiry of 3 recipients p95 under 500 ms server time, reminder run over 200,000 pending items with constant memory, no full scans.

## What exists

| Piece | File | Needs PostgreSQL |
|---|---|---|
| City cover thumbnails (rule, bounded parallelism 8, single flight, failure tolerated) | `RentNearBy.Infrastructure/Services/TripCityCatalog.cs`, `RentNearBy.Core/Utils/CloudinaryThumb.cs` | No (unit tests) |
| 10,000 concurrent bulk enquiry of 3 | `RentNearBy.Tests/Integration/ScaleBulkEnquiryLoadTests.cs` | Yes |
| 200,000 row reminder due scan + EXPLAIN ANALYZE | `RentNearBy.Tests/Integration/ScaleReminderRunBenchmark.cs` | Yes |
| Driver, percentiles, RSS sampler, EXPLAIN helper | `RentNearBy.Tests/Integration/ScaleSupport.cs` | No |

## Run

Use a throw-away database with the current migration applied (the fixture migrates it). Never point this at production.

```
set RENTNEARBY_TEST_DB=Host=localhost;Database=rnb_scale;Username=postgres;Password=...
set RNB_SCALE_USERS=10000        (virtual users, all in flight at once)
set RNB_SCALE_HOSTS=300          (stay listings shared by the users)
set RNB_SCALE_REMINDER_ROWS=200000
set RNB_SCALE_P95_MS=500
dotnet run --project RentNearBy.Tests -- -class "RentNearBy.Tests.Integration.ScaleBulkEnquiryLoadTests"
dotnet run --project RentNearBy.Tests -- -class "RentNearBy.Tests.Integration.ScaleReminderRunBenchmark"
```

Without `RENTNEARBY_TEST_DB` both tests are skipped (they never run in the normal suite or CI). Output lines (latency percentiles, rows written, RSS, EXPLAIN plans) go to the xunit test output.

## What to read in the result

- Bulk: `failed=0`, enquiry rows written equals users x 3 (nothing silently dropped), `p95` under the budget. The harness drives the real handler through `JourneyHarness.AskAsync` (real database, fake push and chat), so it measures the DB transaction path; RabbitMQ publishing is the async outbox relay and is not in this number. Setup of 10,000 users and trips runs 16 at a time and takes minutes.
- Reminder: `hosts` equals 500 (every host found once), `pages` about hosts / page size, RSS growth under 200 MB, and the expiry plan must not show `Seq Scan on "TripEnquiries"`. In the host due plan look for an index scan on `ix_tripenquiries_hostreminder` (partial, `Status IN ('Asked','Countered')`); if the planner picks a scan of `ix_tripenquiries_owner_status` instead, compare `Execution Time` and `Buffers` before changing the index.
- The host scan groups by `OwnerUserId` and keysets on it (`OwnerUserId > last`), so memory is one page at any time regardless of the row count.

## Measured (performance pass, PostgreSQL 18.3 on the dev machine, no PostGIS)

PostGIS is not installed, so the full migration and the Scale* tests could not run. The five Trip tables and their real indexes (from `dotnet ef migrations script`, foreign keys stripped) were loaded into a scratch database and the exact SQL of `TripReminderRunner`, `OutboxRelayService` and `TripTimerService` was run with `EXPLAIN (ANALYZE, BUFFERS)`. Data: 400,000 TripEnquiries (200,000 Asked to 5,000 hosts, 200,000 settled or closed), 200,000 TripShortlistItems (100,000 Active), 70,000 Trips. Single connection, warm cache, laptop disk.

| Query | Before | After | Fix |
|---|---|---|---|
| Reminder traveller keyset (one 2,000-user chunk) | 517 to 622 ms, hashed seq scan of all TripEnquiries (x2) | 156 to 165 ms, index only scan | `ix_tripenquiries_settled` (TripId, StepKey) WHERE Status settled |
| Reminder shortlist active chunk | 90 ms | 34 ms | same index |
| Reminder host keyset / host chunk (2,000 hosts, 80,000 rows) | 110 to 170 ms / 200 to 260 ms | unchanged, uses `ix_tripenquiries_hostreminder` | none needed |
| Expiry pass (500 rows) | 0.15 ms | unchanged | none needed |
| Outbox claim, 400 batches of 500 over 200,000 pending plus 1,000,000 published | 40.5 s (PK scan walked the published rows) | 11.3 s, about 17,800 rows/s, index ordered | ORDER BY "NextAttemptAt", "Id" so `ix_outbox_due` serves the order |
| Reminder outbox insert (unnest, ON CONFLICT DO NOTHING, 2,000 per batch) | 200,000 rows in 9.1 s | n/a | none; a replayed batch inserts 0 rows in 18 ms |
| Shortlist close pass (Booked update, every 5 min) | 115 to 123 ms, seq scan of the table | 78 to 82 ms, index scan | `ix_shortlist_closes` now covers Active and Sent |

Estimated reminder run at this size: 35 traveller chunks and 3 host chunks, roughly 35 x (0.16 + 0.03 + 0.03) + 3 x 0.4 s of query time, plus the outbox inserts above. The full run through `TripReminderRunner.RunAsync` was not executed, so this is an estimate from per-chunk numbers, not a measurement. Memory was not measured.

Code hot spot fixed: the stay and taxi host counters (`TripEnquiriesReceived`, `TripLeadsReceived`) were bumped inside the bulk transaction, so travellers sending to one popular host queued on its row lock and two requests with overlapping hosts could deadlock. They are now bumped after commit.

## Not measured

Not run: the 10,000-user bulk enquiry test and the 200,000-row `ScaleReminderRunBenchmark` (both need PostGIS for the full migration), the full `TripReminderRunner.RunAsync` loop and its memory, RabbitMQ publisher confirms and push delivery latency, FCM multicast, the dead-letter flow, and any HTTP-path latency (p95 of the bulk enquiry is unmeasured). Do not quote those targets as achieved until the tests above have run on a PostGIS database with a broker.

## Cover thumbnails (design notes)

- Covers are resolved once per catalog reload inside the existing single-flight lock, from the spot cache, 8 at a time; a failure leaves that city on its own image (`coverUrl` falls back to `imageUrl` in the DTO).
- Only Ready cities without an image and with spots touch the spot cache, so a reload with images set costs zero extra calls.
- Snapshot `Format` is 3: older Redis copies are rejected and rebuilt. `GET /trips/cities` sends `Cache-Control: private, max-age=60` and an ETag that includes the format when unfiltered.
- Thumbnail transformation is `c_fill,w_480,h_360,q_auto,f_auto`; non-Cloudinary URLs pass through unchanged.

## Outbox backlog and the reminder run (alerts)

- Outbox relay. A publish that fails because the RabbitMQ channel or connection is unavailable does NOT count an attempt (the publisher marks it `broker unavailable:`); the row is retried every 15 s. Only a per-message nack or return counts an attempt and backs off 2, 4, ... 300 s. A row is given up by AGE only: `CreatedAt` older than 72 h (the life of the enquiry). There is no attempt limit any more, so a broker outage of any length loses no push that is still useful.
- Backlog metric. `OutboxRelayService` checks once a minute: count and age of rows with `PublishedAt IS NULL`. Log event `outbox.backlog` (EventId 7001): Warning when the oldest row is older than 5 min, Critical when older than 30 min or when any row passed 72 h. Alert on that event name (Critical pages). Same numbers by hand:
  `SELECT count(*), min("CreatedAt"), now() - min("CreatedAt") AS oldest FROM "OutboxMessages" WHERE "PublishedAt" IS NULL;`
  Rows given up (older than 72 h and unpublished): `SELECT count(*) FROM "OutboxMessages" WHERE "PublishedAt" IS NULL AND "CreatedAt" < now() - interval '72 hours';` (the relay no longer selects them; delete or inspect by hand).
- Reminder run. If `TripReminderRuns` has no finished row for today after 12:00 IST, `TripReminderService` logs Critical `trip.reminders.missed` (EventId 7002) once that day. Check: `SELECT * FROM "TripReminderRuns" WHERE "RunDate" = (now() AT TIME ZONE 'Asia/Kolkata')::date;` (expect `FinishedAt` set).
- Final pushes look back 2 days only; the daily pass in `TripTimerService` stamps older unannounced rows (`FinalPushedAt`) and the purge removes Sent shortlist rows after 30 days.
- Not measured: the new `NOT EXISTS` probes on `Messages` and `TripOffers` and the step-less Final rows (not served by the StepKey-bound `ix_tripenquiries_final`) were run for correctness on a scratch PostgreSQL 18.3 schema, not with `EXPLAIN ANALYZE` at 400,000 rows.

## Taxi request system: launch gates and load test plan (written 2026-11-18, NOTHING MEASURED)

Read this first: no number in this section was measured. Every figure below is a target the system was designed for, copied from `F:/Dhasu/TRIP_TAXI_ARCHITECTURE.md` section 11. In the run that wrote it, no load test, no integration test against Postgres, no FCM delivery and no device test was executed: there is no PostGIS on the dev machine (`F:/Dhasu/TaxiRequest_resume/evidence/preflight_testdb.md`) and `F:/Dhasu/TaxiRequest_resume/MASTER_PLAN.md` section 14 lists these as NOT RUN. The measured tables above are about the Trip enquiry tables and do not cover this feature. Measured results go in the empty table at the end of this section, by whoever runs the plan, with the date and the machine.

### Targets (designed for, not measured) [TRIP_TAXI_ARCHITECTURE section 11]

| Target | Value |
|---|---|
| Dispatch transaction, database time | p95 under 100 ms |
| Accept write | p95 under 150 ms |
| Outbox enqueue to FCM send | p95 under 2 s |
| Push to ring on the device (read from the ack endpoint) | p95 under 5 s |
| Timer lag (due to fired) | p95 under 3 s |
| Duplicate offers and double bookings in the concurrency tests | zero |
| Fairness simulation | each driver's share of offers within 5 percent of its weight share, no driver at 0 |
| Peak assumption for the load test | about 1.2 requests per second and 10 pushes per second, then 10 times that |

### Launch gates (the master switch stays off until every item is done and recorded) [ARCHITECTURE section 11; MASTER_PLAN section 15]

1. PostGIS installed on a test machine and every `[IntegrationFact]` of the feature run and green (matcher under parallel passes, confirm race, due action claim, plan lock race, the two old/new guards, API integration). Command in `RentNearBy.Tests/README.md`. Status: open.
2. The load test plan below run against a staging copy of the server shape (Postgres, Redis, RabbitMQ and the existing background services running) and every target above met. Status: open.
3. The device test of step 5 below done, including the missed rings rule on real phones (`MASTER_PLAN.md` section 14). Status: open.
4. Owner answers to launch gates L1 to L7 (`F:/Dhasu/TaxiRequest_resume/OWNER_GATES.md`, every line OPEN, none decided): route city keys, double booking method, stay lock, unbooked request closing, Name your trip placement, planner numbers and words, old-ask dialog. Status: open.
5. Server database dropped and recreated for the regenerated `InitialCreate` and the update gate set (`CLAUDE.md`, "Deploy after a database reset"). Status: open.
6. Pilot with one hub and a small set of real drivers who finished the permission onboarding, switch off elsewhere; watch the metrics for a week and compare with the targets; widen hub by hub; rollback is the switch (requests show paused, plans still save). [ARCHITECTURE section 13]

### Load test plan (text only; run only when the owner asks) [ARCHITECTURE section 11]

1. Unit tests: state transitions, fair queue ordering, floor rule, accept cap, rating maths (`RentNearBy.Tests/TaxiRequests/`; they run in the normal suite and have run in the phase gates, `evidence/B2.md`).
2. Simulation test: 20 drivers with different weights, 1,000 requests, one driver offline for a window and back, one new driver mid-run (`TaxiFairQueueSimulationTests.cs` is the in-memory form; weights are all 1 in release 1, `TaxiDispatchRules.FairQueueStride`).
3. Integration tests against real Postgres: concurrent dispatch (no shared driver), concurrent select (one booking wins), timer re-validation, crash and restart of the worker, due action claim by two workers. The exclusion constraint of architecture 16.1 is not part of this build (gate L2).
4. Load test: ramp to the peak assumption, then 10 times it, measuring the targets above, with Postgres, Redis, RabbitMQ and the existing hosted services running (including `TaxiMatcherService` and `DueActionsWorker`). Read the numbers from the meter `RentNearBy.TaxiRequests` (`taxi.dispatch.duration`, `taxi.due_actions.lag`, `taxi.push.ack_delay`, `taxi.push.ring_sent`, `taxi.push.ring_acked`) and from `GET /api/v1/admin/taxi-requests/health` (AD5). [MASTER_PLAN 2.9, B3-6]
5. Device test: a short list of real Android phones, at least two with aggressive battery management, app closed, screen locked; measure push-to-ring delay and whether the ring sounds; test ring from the Get ready screen. [ARCHITECTURE section 11; RESEARCH_R3 section 6 in `F:/Dhasu/Analysis_2026_11_18/`]

### Alerts to wire (not measured, not yet verified in production) [MASTER_PLAN 2.9]

Log event 7110 `taxi.due.parked`, 7111 `taxi.due.lag`, 7120 `taxi.match.pass_failed`, 7121 `taxi.request.stuck`, 7130 `taxi.push.ack_low` (hourly ack ratio under 0.9, computed by the AD5 health query). Worker liveness: `/health/ready` checks the `dueActions` and `matcher` heartbeats at 30 s (work package B3-7).

### Results (empty: nothing has been measured)

| Date | Machine and data size | Target | Measured | Pass |
|---|---|---|---|---|
| none | none | none | none | none |

## Chat backplane and replicas (chat regression, BE-SCALE)

- Config `Chat:Backplane:RedisConnection` (env `Chat__Backplane__RedisConnection`), empty = off = the in-memory hub, ONE instance. `Chat:Backplane:ChannelPrefix` (default `rnb-chat`). Set it and SignalR groups and events cross instances; the session revoke (logout, role change, pause, delete) is published on `<prefix>:revoke` and every instance ends its own sockets of that user (`IHubRevokeBus`).
- Replicas rule: 1 while the backplane is empty; N when it is configured. The in-process caches of the table below, and the hosted services, still need their own solution before N > 1 (see the next section).
- Sticky sessions are NOT needed: the app connects with `skipNegotiation` and WebSockets only. Never enable long-polling fallback behind several replicas.
- Traefik: WebSocket idle timeout at least 75 s (server keep-alive 20 s, client timeout 60 s). Rolling deploy: start new, wait for `/health`, then stop old; the app reconnects with jitter and calls sync.
- A socket ends with its JWT (`CloseOnAuthenticationExpiration`, set where the hub is mapped); the app refreshes the token before reconnecting. The token in the query is read only on `/hubs/*`; other routes use the header.
- Per user cap: 5 sockets; the least recently active one goes (`HubConnectionRegistry.Touch` on heartbeat or invocation) and receives `ConnectionEvicted` before it is aborted.
- Redis cost: one channel per `dm_{userId}` and `user_{userId}` group on the backplane; plan Redis memory and CPU for 2 channels x connected users. If Redis is down the backplane drops events (no buffer): after recovery clients must resync (sync endpoint on reconnect / timer). Group size bound: the design assumes about 51 members per room; larger rooms need a SignalR group per room.
- Capacity to size before turning N > 1 on (not measured): Npgsql `MaxPoolSize` x replicas must stay under Postgres `max_connections`; Redis ops per second of the rate limiters (ChatSend, ChatSync, ChatCatchup, DmRead) plus the backplane publish rate.

## Single API instance rule (FB-64, D-26)

The API runs as ONE instance. These caches live in the process memory, so a second instance would serve stale values until
their TTL ends:

| Cache | Where | Invalidation today |
|---|---|---|
| App tabs snapshot `config_app_tabs` | `AppTabCache` | write-through on the admin PUT, this process only |
| Plan catalog `plan_catalog` | `PlanCatalogCache` | version-guarded, admin writes in this process; also feeds the stay quotation monthly cap (`StayQuotationsPerMonth`), so on more than one instance an admin change of that key reaches the others only after the TTL |
| Payment switch `config_payment_feature` (now also the announce date and the switch-on time) | `PaymentFeatureReader` | `Invalidate()` on the admin PUT |
| Trip bookings switch `config_trip_execution` | `TripExecutionFeatureReader` | write-through on the admin PUT |
| Festival cache, roles, stay registration types | `FestivalCache`, `config_roles`, `stay_registration_types` | admin writes in this process |
| Owner announce quiet passes | `OwnerPlansAnnounceJob` (static) | a new announce date is a new key; one hour otherwise |
| Plan lifecycle reconcile day | `PlanLifecycleService` | the payment switch signal |

Before a scale-out: move each of these to a shared Redis version key (bump on write, compare on read) or a Redis value, and
run the hosted services (`PlanLifecycleService`, `PlanPurchaseReconcilerService`, `TripTimerService`, the matcher, the owner
jobs) on one instance only (leader lock or a separate worker deployment). Until then keep `replicas: 1` in Coolify.

## Simple Plans and Events: edge, sockets and capacity (written 2026-12-02, NOTHING MEASURED)

Design of record: `F:\Dhasu\Buddy_resume\trip_simple\arch\ARCHITECTURE.md` sections 5 and 6. Every number below is a target until the load run of this section is recorded in the results table. Load: 20,000 users with the app open, 700 requests per second steady, 2,000 for 60 s peaks, 95% reads, ONE socket per user.

### Connection budget

Two pools on one Postgres (`max_connections` 200).

| Pool | Who uses it | Where it is set | Values |
|---|---|---|---|
| Requests | every HTTP request and hub call (a scope opened inside a request flow) | `DATABASE_URL` (deploy setting) | `Maximum Pool Size=100;Minimum Pool Size=10;Connection Idle Lifetime=60;Timeout=5;Command Timeout=10` |
| Jobs (`Application Name=rnb-jobs`) | every hosted service, start-up (migrate, seed), `PgAdvisoryLock` | code: `JobDb.ConnectionStringFor` (the request string with `Application Name=rnb-jobs;Maximum Pool Size=20`) | cap 20 |

How the choice is made: `DbFlow` marks the async flow of a request (first middleware of `UseEdge`); `ServiceCollectionExtensions.RouteContextByFlow` gives a scope inside a marked flow the pooled request context and any other scope a context on the job pool. No hosted service names a pool. Check on the server: `SELECT application_name, count(*) FROM pg_stat_activity WHERE datname = current_database() GROUP BY 1;` shows `rnb-jobs` at most 20.

`Timeout=5` makes an exhausted request pool fail fast. `Command Timeout=10` is for requests only: the first start on an empty database (migrate + seed of 182,731 cities) runs on the job pool with the same string, so set `Command Timeout` only after the first start, or keep it out of `DATABASE_URL` for that one start.

Request-path lock wait: user-facing writes run `SET LOCAL lock_timeout = '1s'`; a write that does not get its lock answers 429 `TooManyRequests` with `Retry-After: 2` (`LockTimeoutMiddleware`, SQLSTATE 55P03, log event 7204, counter `db.lock.timeout`). The billing pipeline and jobs use 3 s.

### One socket per user

- The app opens ONE hub connection, `/hubs/chat`, WebSockets only with `skipNegotiation`. Banner events (group `district_{id}`, joined with the hub method `JoinDistrict`) and notification events (group `user_{id}`, taxi request groups) travel on it with their old names: `IHubContext<BannerHub>` and `IHubContext<NotificationHub>` are views over the chat socket (`MergedHubContext`). The two old socket paths are no longer mapped.
- At most 5 sockets per user (`HubConnectionRegistry.MaxPerUser`; the oldest is ended). Handshake timeout 10 s, keep-alive 20 s, client timeout 60 s, 8 KB per message.
- Kestrel: upgraded-connection limit 40,000; two listen ports (`Edge__Ports=5000,5001`), registered as two Traefik server URLs.
- Why one: three sockets per user from one proxy to one address:port is 60,000 sockets against 28,232 default source ports (full at about 9,400 users).

### Host limits (proxy machine and API container)

| Setting | Value | Where |
|---|---|---|
| `nofile` | 200,000 | API container (`docker-compose.yml` `ulimits`) and the Traefik container |
| `net.ipv4.ip_local_port_range` | `1024 65535` | proxy machine (`sysctl`) |
| `net.core.somaxconn` | 4096 | proxy machine (`sysctl`) |
| Traefik servers | `http://<api>:5000` and `http://<api>:5001` | `F:\Dhasu\Buddy_resume\trip_simple\build\traefik_outing_limits.yml` |

### Rate limits: three walls

1. Edge (works with Redis stopped): the Traefik file above: 20 requests per second per address with burst 40, 50 requests in flight per address, 50 sockets per address, 60 per minute on the place search host.
2. Redis: every write takes the attempt permit `outing:try:{userId}` (30 per minute, never given back) and then the route quota (given back on a business refusal); a read is ONE fixed-window counter per user per minute (`fw:outing:rd:{userId}:{minute}`, 120; feed 60). Per-address quotas apply only to accounts younger than 24 h and to routes with no signed-in caller; IPv6 is keyed by its /64.
3. Durable caps counted in SQL (creates per day, friend requests per day, waiting caps, invites, reports): they survive a Redis flush.

Redis down: `RedisGuarded` opens for 30 s on a connection or timeout error (log event 7203 once per opening, counter `redis.breaker.open`); while it is open the limiter answers from `LocalRateLimitFallback` (per-instance token bucket, log event 7208 once per opening, counter `limits.local_fallback`), caches read as a miss and the session check reads the database.

### Redis memory

`maxmemory-policy noeviction`. Reason: every rate-limit key carries a TTL, so `volatile-ttl` or `volatile-lru` would evict the limits first. With `noeviction` a full Redis refuses writes with an OOM error: a cache write treats that as a miss (`RedisGuarded`, counter `redis.oom`, the breaker stays closed) and the limiter answers from the local bucket for that call. Alert at 70% of `maxmemory` (`INFO memory`: `used_memory` / `maxmemory`). Check: `redis-cli CONFIG GET maxmemory-policy`.

### Session cache

`sess:{sessionId}` = the live role id of an active session, TTL 60 s; `sessu:{userId}` = the session ids cached for a user (TTL 120 s). Warm request: one Redis GET, no SQL. Logout, role change, admin pause and account deletion call `IHubSessionRevoker`, which first deletes the user's cached sessions (`SessionEndingRevoker`). A not-active session is never cached. Residual: a path that ends a session without that call (a login that replaces the sessions of another device) leaves the old session valid for at most 60 s.

### Alerts

| Event id | Name | Meaning |
|---|---|---|
| 7203 | `outings.cache.breaker_open` | Redis breaker opened (Warning each opening) |
| 7204 | `outings.lock.timeout` | a request waited 1 s for a lock and was answered 429 |
| 7207 | `hub.connections.high` | more than 28,000 sockets (70% of the Kestrel cap) |
| 7208 | `outings.limits.local_fallback` | limits answered from the local bucket |

One line per minute `edge.stats` carries sockets, breaker state, breaker openings, lock timeouts, local limit answers and session cache hits and misses. Meter `RentNearBy.Outings`: `redis.breaker.open`, `redis.oom`, `db.lock.timeout`, `limits.local_fallback`, `session.cache` (tag result), `hub.evicted`, gauge `hub.connections`. Infra alerts outside the app: Redis memory above 70%, Postgres connections above 160 of 200.

### Load test plan (k6; run only when the owner asks, never by an agent)

Scripts: `loadtest/outings/` (README there: seed, tokens, run). Tokens are minted offline by `loadtest/outings/tools/MintTokens` with the STAGING `Jwt:Key`; the API has no token issuer route. Staging sizes: API 8 vCPU / 16 GB, Postgres 8 vCPU / 32 GB with PostGIS, Redis 2 GB `noeviction`.

| Scenario | Script | Pass |
|---|---|---|
| S1 steady browse, 20,000 users, 30 min | `s1_browse.js` | p95 feed and page under 60 ms, p99 under 150 ms, errors under 0.1%, pool wait p99 under 20 ms |
| S2 feed storm, 2,000 requests per second | `s2_feed_storm.js` | feed p95 under 100 ms, p99 under 250 ms |
| S3 sockets, 20,000 idle for 20 min | `s3_sockets.js` | no drops, API memory under 10 GB |
| S4 chat, 100 messages per second | `s4_chat.js` | send p95 under 120 ms |
| S5 limit race | `s5_limit_race.js`, `item_limits.js` | zero users above their limit, zero 5xx |
| S6 seat race | `s6_seat_race.js` | zero outings above seats |
| S7 friend request flood | `s7_friend_spam.js`, `friends_requests_chat.js` | refused with 429, database transactions flat |
| S8 restart under S1 | `s8_restart.js` | connect rate under 1,500 per second, back under the S1 thresholds within 90 s |
| S9 Redis down for 2 min | `s9_redis_down.js` | no 5xx beyond the first second, limits still refuse a flood |
| S10 soak, 4 h | `s10_soak.js` | memory growth under 10%, no pool or lock timeouts |
| S11 hot outing | `s11_hot_outing.js` | at most 50 Waiting on the outing, refused writes never exhaust the pool |
| S12 mass push open with Redis stopped | `s12_mass_push_redis_down.js` | every write route still refuses a flood |
| S13 places edits with 50 watchers | `s13_places_watchers.js` | 40 saves give at most 1 hint per 5 s |
| Taxi and stay on dates | `taxi_stay_dates.js` | no 5xx, date rules answered as designed |

A miss on S1, S3 or S8 opens work order S-OUT (multi-instance); a miss on S2 opens S-CACHE.

### Results (empty: nothing has been measured)

| Date | Machine and data size | Scenario | Target | Measured | Pass |
|---|---|---|---|---|---|
| none | none | none | none | none | none |


## Face verification: load test and failure injection (written 2026-12-10, NOTHING MEASURED)

Plan: `F:/Dhasu/Buddy_resume/face_verify/EXECUTION_PLAN.md` section 4 (architecture) and section 5 (F1..F9). Scripts, seed, injection and the full operator notes: `loadtest/face/` (README there). Staging only, never production, never run by an agent; DB tests on local stay forbidden. Every pass bar is a PROPOSAL in `loadtest/face/config/pass_bars.json` ("to-measure"); they become real only after the B0 benchmark (per-stage latency and RSS on the real CPU, worker count, `OnnxThreads`, `QueueMax`, timeouts, Cloudinary rate limit, duplicate scan at 10k/100k/1M).

### Architecture facts the tests lean on (from the code, not measured)
API never runs a model (`Face:Role=api`); `POST /face/sessions/{id}/frames` answers 202 at once and inserts a `FaceChecks` row `Queued` (the table is the durable queue, claimed with FOR UPDATE SKIP LOCKED by the `face-worker` service); idempotency by `Idempotency-Key` (unique index `ux_facechecks_user_key`); `503 FaceBusy` before the camera when the queue is above `Face:QueueMax` or Redis is down (face routes fail closed); kill switches `FACE_VERIFY_ENABLED` (DB flag + `Face:Enabled`) and `FACE_GATE`; stale `Running` rows are re-queued once by the sweeper then become `Error`.

### Fake worker stub (pure-architecture runs) and the real-model run
Stub: `FACE_WORKER_RUNNER=fake`, `Face__Worker__FakeLatencyMilliseconds`, `FakeFailureRate`, `FakeRejectRate` (files `loadtest/face/config/fake_worker.env` and `docker-compose.face-load.override.yml`; staging also needs `Face__LoadTestBypassIntegrity=true`, refused in Production). Drain rate with the stub = `FACE_WORKER_COUNT / (FACE_FAKE_LATENCY_MS / 1000)` per second; it measures the loop, never model CPU. Capacity (T and W/T of EXECUTION_PLAN 4.7) comes only from the real-model run with consenting staff pairs.

### Capacity formula (fill from B0; values here are NOT measurements)
Throughput = W / T checks per second (W = cores for the worker, T = CPU-seconds of one check). Drain needs W/T >= N/D (20,000 users in 600 s = 33.3 per second as the number to compare). Below it the queue grows to `QueueMax` and `FaceBusy` engages: that is the design and F2 proves it.

### Load test plan (k6; run only when the owner asks, never by an agent)
Staging as in the Simple Plans section above, plus a face worker container (`cpus`, `mem_limit` as in docker-compose.yml, placeholders until B0), face Cloudinary account (or its fake: confirm), Redis 2 GB `noeviction`. Traefik: `Buddy_resume/face_verify/traefik_face_limits.yml` (raise or bypass per-address numbers for the load generators, otherwise the edge is what gets measured). Seed at least 3x the largest stage.

| ID | Scenario | Script / inject | Pass (proposal, config file) |
|---|---|---|---|
| F1 | 1k, 5k, 20k users over a 10 min window | `f1_window.js` (STAGE) | feed p95 < 60 / p99 < 150 ms, submit p95 < 500 ms, only `FaceBusy` non-2xx, zero lost checks, queue drains, zero frames 15 min after, ttr p95/p99 reported |
| F2 | rate x3 for 5 min; spike 5x for 60 s | `f2_over_capacity.js` | `FaceBusy` before the camera, queue <= `QueueMax`, API p95 unchanged, no try consumed, no duplicate idempotency row |
| F3 | kill one worker, then the container | `f3_worker_kill.js` + `inject/f3_kill_worker.sh` | stale Running re-queued once, no double decision, no orphan frame, queue resumes |
| F4 | Cloudinary slow, then down | `f4_cloudinary.js` + `inject/f4_cloudinary.sh` | clean 503 FaceBusy, generic app screen, `CloudinaryDeletions` drains |
| F5 | Redis down 2 min | `f5_redis_down.js` + `inject/f5_redis_down.sh` | face fails closed, rest of API unaffected, recovers alone |
| F5b | Postgres slow on the claim query, pool squeeze | `f5b_postgres.js` + `inject/f5b_postgres.sh` | non-face routes responsive, claim loop backs off, no lost row |
| F6 | admin list, 10,000 AwaitingAdmin, keyset | `f6_admin_list.js`, `seed/explain_f6.sql` | list p95 < 200 ms, detail p95 < 400 ms, `ix_facechecks_review`, no full scan |
| F7 | duplicate scan 100k and 1M vectors | `f7_duplicate_scan.js`, `seed/seed_vectors.sql` | one query within the B0 budget, memory within the worker limit |
| F8 | abuse: device, IP, replay, oversized, repeated key | `f8_abuse.js` | refused before any model, one `checkId` per key, no 5xx |
| F9 | crash loop and poison frame | `f9_poison.js` + `inject/f9_crash_loop.sh` | Error after one retry, queue never blocked, frames deleted |
| soak | steady arrival, long run | `soak.js` | no memory growth, no leftover frames, `CloudinaryDeletions` drains |

### Exact run commands (staging host; full list and operator steps in `loadtest/face/README.md`)
```
docker compose -f docker-compose.yml -f loadtest/face/config/docker-compose.face-load.override.yml --env-file loadtest/face/config/fake_worker.env up -d --build
psql "$STAGING_DB" -v users=60000 -v verified=2000 -f loadtest/face/seed/seed.sql
export LOADTEST_JWT_KEY=<staging Jwt:Key>
dotnet run --project loadtest/face/tools/MintTokens -- --users 60000 --out loadtest/face/tokens.json
dotnet run --project loadtest/face/tools/MintTokens -- --admin --out loadtest/face/admin_token.json
powershell -NoProfile -File loadtest/face/tools/make_assets.ps1
cd loadtest/face && k6 run -e BASE_URL=https://staging... -e CITY_KEYS=... -e STAGE=1k f1_window.js
psql "$STAGING_DB" -v since="'<UTC start>'" -f seed/verify.sql
```
Clean up: `psql "$STAGING_DB" -v cleanup=1 -f seed/seed.sql` (and the same flag in `seed_review_rows.sql`, `seed_vectors.sql`); delete `tokens.json` and `admin_token.json`.

### Not covered by these scripts (said plainly)
Real Play Integrity verdicts (bypass on in staging), real model accuracy, the Cloudinary account rate limit unless staging uses the real face account, and any phone behaviour. Per-run Redis counters (tries, device, IP, bad requests) persist up to 24 h: re-seed or flush between runs.

### Results (empty: nothing has been measured)

| Date | Machine and data size | Scenario | Target | Measured | Pass |
|---|---|---|---|---|---|
| none | none | none | none | none | none |
