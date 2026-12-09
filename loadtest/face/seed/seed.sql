-- Face load-test seed. STAGING ONLY, on a database that already holds the migrated schema (fresh InitialCreate) and the normal seed.
-- Never run on production: it creates users with fake phone numbers and switches the face flag on.
-- NOT RUN. Written 2026-12-10 against the real InitialCreate (FaceChecks, FaceVerifications, Users.FaceStatus, UserPhotos, AppFeatureFlags,
-- Admins, AdminSessions). Every INSERT names its columns: a NOT NULL column added later fails loudly, add it to the list, never relax a constraint.
--
-- Ids are deterministic (md5 of a label) so tools/MintTokens needs no database:
--   user id = md5('lf-user-' || n)::uuid   session id = md5('lf-session-' || n)::uuid
--   admin id = md5('lf-admin-1')::uuid     admin session = md5('lf-admin-session-1')::uuid
--
-- Run:   psql "$STAGING_DB" -v users=60000 -v verified=0 -f seed.sql
--   users     seekers 1..users: role confirmed, profile done, 2 profile photos (the face API needs >= 2), FaceStatus 'None'
--   verified  users (from the top of the range, users-verified+1..users) get FaceStatus 'Verified' + a FaceVerifications row: use them
--             for the scenarios that need the gate open or an already-verified refusal (F8 FaceAlreadyVerified). 0 = none.
-- Seed at least 3x the largest stage (20k stage: 60,000) so soak and repeated stages never reuse a user inside its 3 tries a day.
-- Clean up: psql "$STAGING_DB" -v cleanup=1 -f seed.sql   (users cascade to checks, verifications, photos; tokens.json is deleted by hand)

\if :{?cleanup}
DELETE FROM "Users" WHERE "PhoneNumber" LIKE '+9171%' AND "Username" LIKE 'lf\_%';
DELETE FROM "Admins" WHERE "Id" = md5('lf-admin-1')::uuid;
\quit
\endif

\set ON_ERROR_STOP on
\if :{?verified}
\else
\set verified 0
\endif
BEGIN;

INSERT INTO "Users" ("Id", "PhoneNumber", "Name", "Username", "IsActive", "IsPhoneVerified", "HasUsedPhoneChange",
                     "RoleCorrectionUsed", "IsContactVisible", "RoleId", "RoleConfirmedAt", "FaceStatus", "FaceVerifiedAt",
                     "CompletedTripsCount", "CompletedBookingsCount", "CreatedAt", "UpdatedAt")
SELECT md5('lf-user-' || n)::uuid, '+9171' || lpad(n::text, 8, '0'), 'Face ' || n, 'lf_' || n, true, true, false,
       false, false, '10000000-0000-0000-0000-000000000001', now() - interval '30 days',
       CASE WHEN n > :users - :verified THEN 'Verified' ELSE 'None' END,
       CASE WHEN n > :users - :verified THEN now() - interval '1 day' END,
       0, 0, now() - interval '30 days', now() - interval '30 days'
FROM generate_series(1, :users) AS n
ON CONFLICT DO NOTHING;

INSERT INTO "Sessions" ("Id", "UserId", "CreatedAt", "ExpiresAt", "IsActive")
SELECT md5('lf-session-' || n)::uuid, md5('lf-user-' || n)::uuid, now(), now() + interval '365 days', true
FROM generate_series(1, :users) AS n
ON CONFLICT DO NOTHING;

INSERT INTO "UserProfiles" ("UserId", "Gender", "BirthMonth", "BirthYear", "About", "Interests", "Skills", "Languages",
                            "IsPrivate", "MessagePolicy", "NotifyMessages", "NotifyFriends", "NotifyPlanUpdates",
                            "NotifyProfileViews", "NotifyNearbyTrips", "CompletedAt", "UpdatedAt",
                            "GuidelinesAcceptedAt", "GuidelinesVersion", "FriendCount", "ShowPlusBadge")
SELECT md5('lf-user-' || n)::uuid, CASE WHEN n % 3 = 0 THEN 'Female' ELSE 'Male' END, 1 + n % 12, 1985 + n % 20, '',
       '{}', '{}', '{Hindi}', false, 'Everyone', true, true, true, true, true, now() - interval '30 days',
       now() - interval '30 days', now() - interval '30 days', 1, 0, true
FROM generate_series(1, :users) AS n
ON CONFLICT DO NOTHING;

-- Two profile photos per user (positions 1 and 2). Dummy paths: the face stages of the FAKE runner never read them.
-- The REAL runner needs real pictures behind these rows: see README (real-model runs use the 200 consenting staff pairs, not this seed).
INSERT INTO "UserPhotos" ("UserId", "Position", "PhotoUrl", "FilePath", "CreatedAt")
SELECT md5('lf-user-' || n)::uuid, p, 'https://staging.example.invalid/lf/' || n || '/' || p || '.jpg',
       'lf/' || n || '/' || p || '.jpg', now() - interval '30 days'
FROM generate_series(1, :users) AS n CROSS JOIN generate_series(1, 2) AS p
ON CONFLICT DO NOTHING;

-- Verified users: one FaceVerifications row each (512-byte embedding of 128 floats equal to 1.0, not a real vector (never zero: a zero vector would divide by zero in the duplicate index)).
INSERT INTO "FaceVerifications" ("UserId", "CheckId", "VerifiedAt", "MatchScore", "SpoofScore", "ChallengeResult", "IntegritySummary",
                                 "DeviceHash", "Latitude", "Longitude", "AccuracyM", "MockLocation", "Embedding", "EmbeddingModel", "SelfieModelVersion")
SELECT md5('lf-user-' || n)::uuid, md5('lf-check-' || n)::uuid, now() - interval '1 day', 0.9, 0.95, 'blink,turn_left', 'seed',
       md5('lf-device-' || n), 26.9, 75.8, 20, false, decode(repeat('0000803f', 128), 'hex'), 'seed', 'seed'
FROM generate_series(:users - :verified + 1, :users) AS n
WHERE :verified > 0
ON CONFLICT DO NOTHING;

-- The kill switch row: FACE_VERIFY_ENABLED on. FACE_GATE stays as the owner has it (the gate is NOT part of the load test).
UPDATE "AppFeatureFlags" SET "IsEnabled" = true, "UpdatedAt" = now() WHERE "FeatureKey" = 'FACE_VERIFY_ENABLED';
INSERT INTO "AppFeatureFlags" ("FeatureKey", "IsEnabled", "PaymentProvider", "UpdatedAt")
SELECT 'FACE_VERIFY_ENABLED', true, 'Play', now()
WHERE NOT EXISTS (SELECT 1 FROM "AppFeatureFlags" WHERE "FeatureKey" = 'FACE_VERIFY_ENABLED');

-- One admin and one live admin session (F6 token). Password hash is a placeholder: nobody can log in as this admin.
INSERT INTO "Admins" ("Id", "Email", "PasswordHash", "PhoneNumber", "Name", "IsActive", "FailedLogins", "CreatedAt", "UpdatedAt")
VALUES (md5('lf-admin-1')::uuid, 'lf-admin@loadtest.invalid', '!', '+917100000000', 'Load admin', true, 0, now(), now())
ON CONFLICT DO NOTHING;
INSERT INTO "AdminSessions" ("Id", "AdminId", "CreatedAt", "ExpiresAt", "IsActive")
VALUES (md5('lf-admin-session-1')::uuid, md5('lf-admin-1')::uuid, now(), now() + interval '30 days', true)
ON CONFLICT DO NOTHING;

COMMIT;

ANALYZE "Users";
ANALYZE "Sessions";
ANALYZE "UserProfiles";
ANALYZE "UserPhotos";
ANALYZE "FaceVerifications";

-- FaceChecks, FaceVerifications and Users.FaceStatus for the checks themselves are written by the API and the worker under test, never by this file.
