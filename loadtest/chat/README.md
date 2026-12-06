# Chat soak (staging)

Written 2026-12-06 (package BE-SOAK). NOTHING here has been run by an agent. The owner runs it against STAGING only; it writes plans, join requests and chat messages for the seeded load-test users. Never point it at production.

Two layers prove the fan-out:

| Layer | What it proves | Where |
|---|---|---|
| In-memory soak (unit test, no network, no database) | The real `SocialAfterCommit` + `SocialFlushQueue` + `SocialHubEvents` deliver every seq once and per-user in enqueue order to 5,000 subscribers in 400 rooms (up to 50 members, 20 concurrent senders per room, random delays, 5% failing sends, ~1% sends failing every retry). Phase A is a deterministic forced queue overflow (hub stuck, no other fault); phase B is throttled in waves below the queue capacity, so it cannot overflow. A lost message is always either seen as a gap or followed by a `DmResync` whose hub call started after the loss, and the client rule (apply by seq, page a fake `afterSeq` store) ends with zero loss. A second test fails the fallback resync for part of the audience and expects the server to retry (it needs the BE-FANOUT fix to pass). | `RentNearBy.Tests/Social/Chat/SocialFanoutSoakTests.cs` (with `FakeHubContext.cs`), run with the normal test command |
| Staging soak (this folder) | Real sockets, real Postgres room lock, real restart: final per-room seq equality for every member, p95 send-to-receive latency, gap-fill count. | `soak.mjs` |

What stays unproven until `soak.mjs` runs: the Postgres room-lock hold time under 10 senders on a 51-member room, the real Redis backplane, Traefik, JWT cost, reconnect storms after an API restart, DB pool and Redis rate-limit capacity at 100,000 sockets. `soak.mjs` covers 200 sockets only; 100,000 is extrapolated by the capacity numbers in `SCALE_RUNBOOK.md`, not measured.

## Run the unit soak

```
dotnet run --project RentNearBy.Tests --no-build -- -class "RentNearBy.Tests.Social.Chat.SocialFanoutSoakTests"
```

It has a 90 s budget on a laptop. A failing message names the numbers (`deliveredDmMessage`, `lostPairs`, `lostBurst`, `lostPoison`, `silent`, `gapFillRooms`, `resyncSubs`, `overflowResyncs`, `hubCalls`, `ms`).

## Run the staging soak

Prerequisites: Node 20+ (22 tested for syntax only), staging API with Redis and Postgres as in `loadtest/outings/README.md`, the seeded users and `tokens.json` of `loadtest/outings` (section 2 there: `tools/MintTokens`, staging `Jwt:Key` only), and users that may send freely (Plus, or payment off; a Free user is stopped by the 1-message quota and the script then reports `sendFailed`).

```
cd Backend/loadtest/chat
npm init -y
npm i @microsoft/signalr ws

# 1) build 20 rooms x 50 members through the API (public plans, everybody asks, the owner accepts); writes rooms.built.json
node soak.mjs --base https://staging.example --tokens ../outings/tokens.json --city-key 210000001 --sockets 200 --rooms-count 20 --members 50 --minutes 30 --restart-at 15 --restart-cmd "docker restart rnb-api"

# 2) rerun on the same rooms
node soak.mjs --base https://staging.example --tokens ../outings/tokens.json --rooms rooms.built.json --minutes 30
```

`--city-key` must be a LIVE Atlas city key of staging (`GET /api/v1/trips/cities`). The room build calls `POST /trips`, `POST /trips/{id}/join-requests`, `POST /trips/join-requests/{id}/accept` and reads `member.chatRoomId` from `GET /trips/{id}`; it has not been run, so if a response shape differs, build the rooms by hand and pass `--rooms rooms.json` as `[{ "roomId": "...", "members": [tokenIndex, ...] }]`.

Behaviour, all flags optional: 1 message per second per room (`--rate`), 10% of the sockets killed every 60 s (`--kill-every`, `--kill-fraction`; a killed or dropped socket reconnects itself with backoff and jitter and then gap-fills), one API restart at minute 15 (`--restart-at`, `--restart-cmd`; without a command the script prints a line and you restart the API by hand; `0` = none), a 45 s settle after the traffic stops (`--settle`).

Pass (exit code 0 and the word `PASS`): every member of every room ends at the room's last seq (read from the API), zero `sendFailed`, p95 send-to-receive at most `--p95-ms` (default 2000). The agreed pass number for the room lock is p99 send under 300 ms: read it from the API log or the meter below, the script measures the receive side only.

The report is `soak_report.json`: sent, applied, duplicate (a seq arriving twice), gapSeen, gapFillCalls, gapFilled, resyncs (DmResync received), reconnects, kills, p50/p95/p99, and per room `lastSeq` and `membersBehind`. The client moves its cursor over legal seq holes (to `firstLiveSeq - 1` and, on the last page, to `lastSeq`), so a member is behind only if its head is below `lastSeq` or a seq stays parked. A healthy run has `duplicate` near 0 (a duplicate is harmless, the client ignores it), `gapFilled` small and `membersBehind` 0 everywhere.

## What to read on the server

The chat meter is `RentNearBy.Outings` (`ChatMetrics.MeterName`): `chat.send.duration`, `chat.send.lock_type`, `chat.event.queued|sent|failed`, `chat.flush.lag`, `chat.flush.dropped`, `chat.sync.requests`, `chat.gap.reported`. This repo exposes no scrape endpoint for it, so read it on the host with `dotnet-counters monitor --name <api process> RentNearBy.Outings` (or your collector). After the run: `chat.flush.dropped` should be 0 outside the restart, `chat.event.failed` small and not growing, `chat.flush.lag` p95 under 500 ms.

Also read: API log events `social.hub.overflow_resync`, `social.hub.flush_failed`, `social.hub.send_failed`; Postgres `pg_stat_activity` (request pool well under the Npgsql maximum while 200 senders post); Redis `INFO commandstats` for the rate-limit scripts.

Sockets use WebSockets only with `skipNegotiation` (same as the app), so no sticky sessions are needed behind several API replicas; do not enable the long-polling fallback.

## Record

Add the numbers to the results table of `Backend/SCALE_RUNBOOK.md` (date, machine, sockets, rooms, p95, `roomsEqual`, gap-fill count) and delete `tokens.json` and `rooms.built.json` afterwards.
