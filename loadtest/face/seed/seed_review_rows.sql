-- F6: N rows in AwaitingAdmin for the admin list (keyset paging) and detail. STAGING ONLY. NOT RUN.
-- Users of their own (label prefix lr, phone +9173...), FaceStatus 'Review', one check each, created over the last 7 days so keyset order spreads.
-- Run:   psql "$STAGING_DB" -v rows=10000 -f seed_review_rows.sql      Clean up: -v cleanup=1
-- The rows hold dummy frame paths (3 each). If detail answers 5xx because a signed URL cannot be made for a non-existent public id, that is a real
-- finding to record, not something to hide: re-run with real uploaded frames for a few rows (README, F6).

\if :{?cleanup}
DELETE FROM "Users" WHERE "PhoneNumber" LIKE '+9173%' AND "Username" LIKE 'lr\_%';
\quit
\endif

\set ON_ERROR_STOP on
BEGIN;

INSERT INTO "Users" ("Id", "PhoneNumber", "Name", "Username", "IsActive", "IsPhoneVerified", "HasUsedPhoneChange",
                     "RoleCorrectionUsed", "IsContactVisible", "RoleId", "RoleConfirmedAt", "FaceStatus",
                     "CompletedTripsCount", "CompletedBookingsCount", "CreatedAt", "UpdatedAt")
SELECT md5('lr-user-' || n)::uuid, '+9173' || lpad(n::text, 8, '0'), 'Review ' || n, 'lr_' || n, true, true, false,
       false, false, '10000000-0000-0000-0000-000000000001', now() - interval '30 days', 'Review',
       0, 0, now() - interval '30 days', now() - interval '30 days'
FROM generate_series(1, :rows) AS n
ON CONFLICT DO NOTHING;

INSERT INTO "UserPhotos" ("UserId", "Position", "PhotoUrl", "FilePath", "CreatedAt")
SELECT md5('lr-user-' || n)::uuid, p, 'https://staging.example.invalid/lr/' || n || '/' || p || '.jpg', 'lr/' || n || '/' || p || '.jpg', now() - interval '30 days'
FROM generate_series(1, :rows) AS n CROSS JOIN generate_series(1, 2) AS p
ON CONFLICT DO NOTHING;

INSERT INTO "FaceChecks" ("Id", "UserId", "CreatedAt", "State", "IdempotencyKey", "Challenge", "ModelVersion", "PhotoCount", "FrameCount", "Attempt",
                          "StartedAt", "FinishedAt", "MatchScore", "SpoofScore", "ChallengePassed", "IntegritySummary", "DuplicateFlag",
                          "DeviceHash", "Latitude", "Longitude", "AccuracyM", "MockLocation", "Embedding", "FramePaths", "FramesExpireAt")
SELECT md5('lr-check-' || n)::uuid, md5('lr-user-' || n)::uuid, now() - (n % 10080) * interval '1 minute', 'AwaitingAdmin',
       md5('lr-user-' || n) || ':1', 'blink,turn_left', 'seed', 2, 3, 1,
       now() - (n % 10080) * interval '1 minute', now() - (n % 10080) * interval '1 minute' + interval '5 seconds', 0.8, 0.9, true, 'seed', (n % 50 = 0),
       md5('lr-device-' || n), 26.9, 75.8, 20, false, decode(repeat('0000803f', 128), 'hex'),
       ARRAY['lr/' || n || '/f1.jpg', 'lr/' || n || '/f2.jpg', 'lr/' || n || '/f3.jpg'], now() + interval '7 days'
FROM generate_series(1, :rows) AS n
ON CONFLICT DO NOTHING;

COMMIT;
ANALYZE "FaceChecks";
