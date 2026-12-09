# Load tests: face verification (k6) - EXECUTION_PLAN section 5, scenarios F1..F9

Written 2026-12-10 by lane TST-LOAD. NOTHING here has been run (no k6, no staging, no DB test on local). No agent runs these scripts: the main session
runs them from the shell on the owner's word, against STAGING only. Every pass bar is a PROPOSAL marked to-measure in `config/pass_bars.json`; until the
B0 benchmark exists no number here is a result. Results go into `Backend/SCALE_RUNBOOK.md` (section "Face verification").

Never point any of this at production: the seed creates users with fake phone numbers and switches the face flag on; the worker stub and the integrity
bypass are refused by startup when the environment is Production (`FaceOptionsRules`, `FaceWorkerOptionsRules`).

## What is here

| File | Scenario |
|---|---|
| `f1_window.js` | F1 1k / 5k / 20k users over a window (`STAGE`), plus background browse |
| `f2_over_capacity.js` | F2 rate x3 for 5 min, or `SCENARIO=spike` (5x for 60 s) |
| `f3_worker_kill.js` + `inject/f3_kill_worker.sh` | F3 kill one worker, then the whole worker container |
| `f4_cloudinary.js` + `inject/f4_cloudinary.sh` | F4 Cloudinary slow, then down |
| `f5_redis_down.js` + `inject/f5_redis_down.sh` | F5 Redis down 2 min, face fails closed |
| `f5b_postgres.js` + `inject/f5b_postgres.sh` | F5b Postgres slow on the claim query, connection squeeze |
| `f6_admin_list.js`, `seed/seed_review_rows.sql`, `seed/explain_f6.sql` | F6 admin list 10,000 rows, keyset paging, EXPLAIN |
| `f7_duplicate_scan.js`, `seed/seed_vectors.sql` | F7 duplicate scan 100k / 1M (real worker) |
| `f8_abuse.js` | F8 device, IP, replay, oversized, repeated key, bad requests, already verified |
| `f9_poison.js` + `inject/f9_crash_loop.sh` | F9 crash loop and a poison picture |
| `soak.js` | Soak: steady arrival for a long run (`soak.users_per_hour`, `soak.duration`) |
| `lib/common.js`, `lib/flow.js` | helpers: pass-bar loader, counters, the app flow (session, multipart frames, poll with back-off) |
| `config/pass_bars.json` | ALL thresholds and stage sizes (to-measure) |
| `config/fake_worker.env`, `config/docker-compose.face-load.override.yml` | fake worker model stub and staging switches |
| `seed/seed.sql`, `seed/verify.sql` | users, photos, flag, admin; after-run proof queries |
| `tools/MintTokens`, `tools/make_assets.ps1` | offline token minter (users and one admin), picture files |
| `inject/sample_queue.sh`, `inject/env.sh` | queue depth sampler, shared settings |

## Fake worker model stub (pure architecture runs)

`Face:Worker:Runner=fake` (`FakeFaceStageRunner`) sleeps `Face:Worker:FakeLatencyMilliseconds` (spread over six stage timers), throws at
`FakeFailureRate`, rejects (`AutoRejected`) at `FakeRejectRate`, and passes the rest (they end `AwaitingAdmin`, user state `Review`). It reads no picture.
It measures the loop (claim, concurrency, sweeper, notices, results), NOT model CPU: the capacity numbers (T, W/T of EXECUTION_PLAN 4.7) come only from
the REAL-model run (B0, F7 and a real F1 slice). Set it up with `config/fake_worker.env` and the override file; with the stub the drain rate is
`FACE_WORKER_COUNT / (FACE_FAKE_LATENCY_MS / 1000)` checks per second, which is the `BASE_RATE` for F2 to F5b and F9.

## Real-model runs (capacity, F7, F9 poison)

`FACE_WORKER_RUNNER=real`. The synthetic pictures of `make_assets.ps1` show no face: the real worker answers NotPassed. For a meaningful capacity run
use consenting staff pairs (at least 200, B0): their profile photos must be real rows in `UserPhotos` (Cloudinary) and their selfie frames real
files; this seed cannot produce that. Ask the owner for the pairs and the server numbers (`nproc`, `free -m`) first; do not run the capacity stage
on guessed values.

## Order and exact commands (staging host, repo root = F:/Dhasu/Backend or its checkout there)

```
# 0. staging up with the stub (Linux host)
docker compose -f docker-compose.yml -f loadtest/face/config/docker-compose.face-load.override.yml --env-file loadtest/face/config/fake_worker.env up -d --build
# 1. seed (60,000 users = 3x the 20k stage; 2,000 Verified for F8; flag FACE_VERIFY_ENABLED on). city_keys is not needed by the face seed.
psql "$STAGING_DB" -v users=60000 -v verified=2000 -f loadtest/face/seed/seed.sql
# 2. tokens (STAGING Jwt:Key only, never committed)
export LOADTEST_JWT_KEY=<staging Jwt:Key>
dotnet run --project loadtest/face/tools/MintTokens -- --users 60000 --out loadtest/face/tokens.json
dotnet run --project loadtest/face/tools/MintTokens -- --admin --out loadtest/face/admin_token.json
# 3. pictures
powershell -NoProfile -File loadtest/face/tools/make_assets.ps1
# 4. run (k6 paths: scripts in loadtest/face, TOKENS and BARS are relative to lib/)
cd loadtest/face
k6 run -e BASE_URL=https://staging... -e CITY_KEYS=210000001,210000002 -e STAGE=1k f1_window.js      # prove the script small first: -e WINDOW_S=120
psql "$STAGING_DB" -v since="'<UTC start of the run>'" -f seed/verify.sql
```

Per scenario (after F1 passes at 1k; BASE_RATE = drain rate, see above):

| ID | Command | Operator step |
|---|---|---|
| F1 5k, 20k | `k6 run -e STAGE=5k ... f1_window.js` then `STAGE=20k` (20k needs several load-generator machines: `max_vus` 22,000 and `ulimit -n`; split with `-e USER_FROM=` per machine and a per-machine rate) | `inject/sample_queue.sh 5 \| tee queue_f1.log`; then `verify.sql` |
| F2 | `k6 run -e BASE_RATE=<r> f2_over_capacity.js` and `-e SCENARIO=spike` | `sample_queue.sh`; max queued must stay <= QueueMax |
| F3 | `k6 run -e BASE_RATE=<r> f3_worker_kill.js` | start `inject/f3_kill_worker.sh` at the same moment |
| F4 | `k6 run -e BASE_RATE=<r> -e CHECK_TRIES=1 f4_cloudinary.js` | `inject/f4_cloudinary.sh` (FROM=120) |
| F5 | `k6 run -e BASE_RATE=<r> f5_redis_down.js` | `inject/f5_redis_down.sh` (FROM=120 FOR=120) |
| F5b | `k6 run -e BASE_RATE=<r> f5b_postgres.js` | worker behind toxiproxy, `inject/f5b_postgres.sh` |
| F6 | `psql ... -v rows=10000 -f seed/seed_review_rows.sql`; `k6 run -e ADMIN_TOKEN=./admin_token.json f6_admin_list.js`; `psql ... -f seed/explain_f6.sql` | none |
| F7 | `psql ... -v vectors=100000 -v model="'<model key>'" -f seed/seed_vectors.sql`; wait 60 s; `k6 run f7_duplicate_scan.js`; repeat for 1000000 (real worker) | read the worker log scan time and `docker stats` |
| F8 | `k6 run -e SCENARIO=device f8_abuse.js` (then ip, replay, oversized, repeatkey, badrequests; `verified` after `seed -v verified=2000`) | flush the face Redis keys of the test users between cases |
| F9 | `k6 run -e BASE_RATE=<r> -e POISON_PCT=0.05 -e SCENARIO=f9 f9_poison.js` | real worker for poison; `inject/f9_crash_loop.sh` for the crash loop |

Soak: `k6 run -e BASE_URL=... -e SOAK=4h soak.js` with `sample_queue.sh` running; the 4 h length is a proposal, decide it with the owner. Read worker/API RSS, leftover frames (`verify.sql` 6), `CloudinaryDeletions` (`verify.sql` 7) at hour 1 and at the end.

## Gaps the scripts cannot close (read before the first run)

1. One run uses real counters: tries (3/day per user), sessions (6/h), device (6/24h), IP (30/h), bad requests (10/h) live in Redis for up to 24 h. A second
   run with the same users judges the first run's counters. Seed enough users (3x) and flush `face:*` keys of `lf` users, or re-seed with a new label range, between runs.
2. The IP limit (30/h per address) and the CGNAT stance mean a single load generator cannot submit more than 30 sessions/h unless staging raises
   `Face:IpPerHour` for the generator addresses, or generators run from many addresses. This is the first wall a 1k run meets; set it in staging config and
   write that value in the runbook, never raise it in production. (Same for the Traefik per-address middleware of `traefik_face_limits.yml`.)
3. Stage sizes need `Face:QueueMax` (2,000 proposal) respected: with 5k and 20k users in 10 minutes the queue WILL reach `QueueMax` unless W/T >= N/D;
   `FaceBusy` then appears in F1 by design, and F1's "only FaceBusy as non-2xx" bar allows exactly that. A 5k/20k run with zero FaceBusy and zero queue growth says
   the stub is faster than the plan assumes.
4. `GET /face/status` is behind the flag (503 FaceDisabled while off); `GET /face/checks/{id}` is not. The polls use only the latter.
5. `FaceVerifications.DeviceHash` has no index (FaceAdminSql.DeviceAccountsSql comment): the admin detail does a full scan of that table. With the F7
   vectors in place, F6 detail may miss its bar for that reason; `explain_f6.sql` shows it. Record it, do not hide it.
6. Admin detail signs frame URLs of `FramePaths`; the seeded dummy paths are not real uploads. If the detail answers 5xx for that reason it is a finding
   about the seed, re-run with real frames for a few rows.
7. Cloudinary rate limit (OPS-06) cannot be seen from k6: the store is exercised only through real uploads, i.e. with the REAL Cloudinary face account at
   staging (or its fake). Which one staging uses decides whether F4 and the upload part of F1 mean anything: confirm with the owner.
8. Soak length and the abuse-limit values are owner decisions (CHANGE_SPEC 15.A).
