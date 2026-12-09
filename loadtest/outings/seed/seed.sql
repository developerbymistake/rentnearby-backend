-- Load-test seed for Simple Plans and Events. STAGING ONLY, on a database that already holds the migrated schema and
-- the normal seed (roles, districts, plans). Never run on production: it creates users with fake phone numbers.
--
-- Written 2026-12-02 against the EF model, before the fresh InitialCreate existed and before any run. Every INSERT
-- names its columns, so a NOT NULL column added later fails loudly here: add it to the list, do not relax a constraint.
--
-- Ids are deterministic (md5 of a label), so tools/MintTokens can mint a token for user N without reading the database:
--   user id    = md5('lt-user-' || n)::uuid
--   session id = md5('lt-session-' || n)::uuid
--
-- Run:  psql "$STAGING_DB" -v users=200000 -v plans=100000 -v events=20000 -v city_keys="'{210000001,210000002,210000003}'" -f seed.sql
--   users      seekers created (1..users)
--   plans      public exact-date plans (owners 1..plans, one each)
--   events     public events (owners plans+1..plans+events)
--   city_keys  bigint[] of LIVE Atlas city keys of the staging catalog (read them from GET /api/v1/trips/cities)
--
-- Clean up:  psql "$STAGING_DB" -f seed.sql -v cleanup=1   (deletes every lt-* user; trips and members go by cascade)

\if :{?cleanup}
DELETE FROM "Users" WHERE "PhoneNumber" LIKE '+9170%' AND "Username" LIKE 'lt\_%';
\quit
\endif

\set ON_ERROR_STOP on
BEGIN;

-- 1. Users (seekers, role confirmed, created 30 days ago so no new-account brake applies).
INSERT INTO "Users" ("Id", "PhoneNumber", "Name", "Username", "IsActive", "IsPhoneVerified", "HasUsedPhoneChange",
                     "RoleCorrectionUsed", "IsContactVisible", "RoleId", "RoleConfirmedAt",
                     "CompletedTripsCount", "CompletedBookingsCount", "CreatedAt", "UpdatedAt")
SELECT md5('lt-user-' || n)::uuid, '+9170' || lpad(n::text, 8, '0'), 'Load ' || n, 'lt_' || n, true, true, false,
       false, false, '10000000-0000-0000-0000-000000000001', now() - interval '30 days',
       0, 0, now() - interval '30 days', now() - interval '30 days'
FROM generate_series(1, :users) AS n
ON CONFLICT DO NOTHING;

-- 2. One live session per user (365 days).
INSERT INTO "Sessions" ("Id", "UserId", "CreatedAt", "ExpiresAt", "IsActive")
SELECT md5('lt-session-' || n)::uuid, md5('lt-user-' || n)::uuid, now(), now() + interval '365 days', true
FROM generate_series(1, :users) AS n
ON CONFLICT DO NOTHING;

-- 3. Traveller profiles (every third user Female, guidelines accepted).
INSERT INTO "UserProfiles" ("UserId", "Gender", "BirthMonth", "BirthYear", "About", "Interests", "Skills", "Languages",
                            "IsPrivate", "MessagePolicy", "NotifyMessages", "NotifyFriends", "NotifyPlanUpdates",
                            "NotifyProfileViews", "NotifyNearbyTrips", "CompletedAt", "UpdatedAt",
                            "GuidelinesAcceptedAt", "GuidelinesVersion", "FriendCount", "ShowPlusBadge")
SELECT md5('lt-user-' || n)::uuid, CASE WHEN n % 3 = 0 THEN 'Female' ELSE 'Male' END, 1 + n % 12, 1985 + n % 20, '',
       '{}', '{}', '{Hindi}', false, 'Everyone', true, true, true, true, true, now() - interval '30 days',
       now() - interval '30 days', now() - interval '30 days', 1, 0, true
FROM generate_series(1, :users) AS n
ON CONFLICT DO NOTHING;

-- 4. Public plans with exact dates (start in 5..60 days, 0..3 nights, 6 seats), spread over the given cities.
INSERT INTO "Trips" ("Id", "OwnerUserId", "Kind", "State", "Visibility", "JoinGender", "Title", "About",
                     "CityKey", "CityName", "StateName", "CityLatitude", "CityLongitude",
                     "DateMode", "StartDate", "EndDate", "EndsAt", "Seats", "MemberCount",
                     "InviteCode", "InviteCodeExpiresAt", "InviteLinkUses", "EditVersion", "PlacesVersion",
                     "CreatedAt", "UpdatedAt")
SELECT md5('lt-plan-' || n)::uuid, md5('lt-user-' || n)::uuid, 'P', 'A', 'P', 'A', 'Load plan ' || n, '',
       (:city_keys::bigint[])[1 + n % array_length(:city_keys::bigint[], 1)], 'Load city', 'Load state', 29.38, 79.45,
       'X', d.start_date, d.start_date + (n % 4), ((d.start_date + (n % 4) + 1)::timestamp AT TIME ZONE 'Asia/Kolkata'),
       6, 0, gen_random_uuid(), now() + interval '7 days', 0, 1, 0,
       now() - (n % 1000) * interval '1 minute', now() - (n % 1000) * interval '1 minute'
FROM generate_series(1, :plans) AS n
CROSS JOIN LATERAL (SELECT ((now() AT TIME ZONE 'Asia/Kolkata')::date + 5 + n % 56) AS start_date) AS d
ON CONFLICT DO NOTHING;

-- 5. Public events (in 2..20 days at 18:00 IST, 10 seats).
INSERT INTO "Trips" ("Id", "OwnerUserId", "Kind", "State", "Visibility", "JoinGender", "Title", "About",
                     "CityKey", "CityName", "StateName", "CityLatitude", "CityLongitude",
                     "StartDate", "EndDate", "EventAt", "PlaceName", "PlaceDetail", "PlaceRef", "PlaceLatitude", "PlaceLongitude",
                     "EndsAt", "Seats", "MemberCount",
                     "InviteCode", "InviteCodeExpiresAt", "InviteLinkUses", "EditVersion", "PlacesVersion",
                     "CreatedAt", "UpdatedAt")
SELECT md5('lt-event-' || n)::uuid, md5('lt-user-' || (:plans + n))::uuid, 'E', 'A', 'P', 'A', 'Load event ' || n, '',
       (:city_keys::bigint[])[1 + n % array_length(:city_keys::bigint[], 1)], 'Load city', 'Load state', 29.38, 79.45,
       d.day, d.day, (d.day + time '18:00') AT TIME ZONE 'Asia/Kolkata', 'Load venue', 'Load city', 'spot:load-' || n, 29.38, 79.45,
       ((d.day + 1)::timestamp AT TIME ZONE 'Asia/Kolkata'), 10, 0,
       gen_random_uuid(), now() + interval '7 days', 0, 1, 0,
       now() - (n % 1000) * interval '1 minute', now() - (n % 1000) * interval '1 minute'
FROM generate_series(1, :events) AS n
CROSS JOIN LATERAL (SELECT ((now() AT TIME ZONE 'Asia/Kolkata')::date + 2 + n % 19) AS day) AS d
ON CONFLICT DO NOTHING;

-- 6. Friend links: user n and n+1 are friends (two rows per pair), for the first 100,000 users or all of them.
INSERT INTO "Friendships" ("UserId", "FriendUserId", "CreatedAt")
SELECT a, b, now() - interval '10 days'
FROM generate_series(1, LEAST(:users, 100000) - 1) AS n
CROSS JOIN LATERAL (VALUES (md5('lt-user-' || n)::uuid, md5('lt-user-' || (n + 1))::uuid),
                           (md5('lt-user-' || (n + 1))::uuid, md5('lt-user-' || n)::uuid)) AS p(a, b)
ON CONFLICT DO NOTHING;

UPDATE "UserProfiles" p SET "FriendCount" = c.cnt
FROM (SELECT "UserId", count(*)::int AS cnt FROM "Friendships" GROUP BY "UserId") c
WHERE c."UserId" = p."UserId" AND p."FriendCount" <> c.cnt;

COMMIT;

ANALYZE "Users";
ANALYZE "Sessions";
ANALYZE "UserProfiles";
ANALYZE "Trips";
ANALYZE "Friendships";

-- Members, join requests and chat rooms are NOT seeded: the scripts create them through the API (join, accept, send),
-- so the stored counters (MemberCount, LastSeq) are written by the code under test, never by this file.
