-- F7: N stored face vectors for the duplicate scan (100k / 1M). STAGING ONLY. NOT RUN. Needs the REAL worker (the fake runner does no scan).
-- One FaceVerifications row per user (users of their own, prefix lv, phone +9172...). 1000 distinct 128-float little-endian vectors are built once
-- and reused by modulo: that exercises the scan cost (N x 128 multiply-adds) and the memory of the index, not recognition quality.
-- Run:   psql "$STAGING_DB" -v vectors=100000 -v model="'<EmbeddingModel of models.json>'" -f seed_vectors.sql
--   model  MUST equal the worker's embedding model key (read it from FACE_MODEL_DIR/models.json or the worker start log); otherwise the scan skips
--          every row and the run measures nothing.
-- Clean up: psql "$STAGING_DB" -v cleanup=1 -f seed_vectors.sql      The worker reloads its index every Face:DuplicateReloadSeconds (60 s default):
-- wait that long (or restart the worker) after seeding, and note Face:DuplicateMaxVectors (default 1,000,000: a bigger seed is truncated and logged).

\if :{?cleanup}
DELETE FROM "Users" WHERE "PhoneNumber" LIKE '+9172%' AND "Username" LIKE 'lv\_%';
\quit
\endif

\set ON_ERROR_STOP on
BEGIN;

CREATE TEMP TABLE lv_templates (k int PRIMARY KEY, v bytea NOT NULL) ON COMMIT DROP;
DO $$
DECLARE k int; i int; b bytea; f real;
BEGIN
  FOR k IN 0..999 LOOP
    b := decode(repeat('00', 512), 'hex');
    FOR i IN 0..127 LOOP
      f := (random() * 2 - 1)::real;
      -- float4send is big-endian: copy its 4 bytes reversed into the little-endian slot.
      b := set_byte(b, i*4 + 0, get_byte(float4send(f), 3));
      b := set_byte(b, i*4 + 1, get_byte(float4send(f), 2));
      b := set_byte(b, i*4 + 2, get_byte(float4send(f), 1));
      b := set_byte(b, i*4 + 3, get_byte(float4send(f), 0));
    END LOOP;
    INSERT INTO lv_templates VALUES (k, b);
  END LOOP;
END $$;

INSERT INTO "Users" ("Id", "PhoneNumber", "Name", "Username", "IsActive", "IsPhoneVerified", "HasUsedPhoneChange",
                     "RoleCorrectionUsed", "IsContactVisible", "RoleId", "RoleConfirmedAt", "FaceStatus", "FaceVerifiedAt",
                     "CompletedTripsCount", "CompletedBookingsCount", "CreatedAt", "UpdatedAt")
SELECT md5('lv-user-' || n)::uuid, '+9172' || lpad(n::text, 8, '0'), 'Vec ' || n, 'lv_' || n, true, true, false,
       false, false, '10000000-0000-0000-0000-000000000001', now() - interval '30 days', 'Verified', now() - interval '1 day',
       0, 0, now() - interval '30 days', now() - interval '30 days'
FROM generate_series(1, :vectors) AS n
ON CONFLICT DO NOTHING;

INSERT INTO "FaceVerifications" ("UserId", "CheckId", "VerifiedAt", "MatchScore", "SpoofScore", "ChallengeResult", "IntegritySummary",
                                 "DeviceHash", "Latitude", "Longitude", "AccuracyM", "MockLocation", "Embedding", "EmbeddingModel", "SelfieModelVersion")
SELECT md5('lv-user-' || n)::uuid, md5('lv-check-' || n)::uuid, now() - interval '1 day', 0.9, 0.95, 'blink,turn_left', 'seed',
       md5('lv-device-' || n), 26.9, 75.8, 20, false, t.v, :model, 'seed'
FROM generate_series(1, :vectors) AS n JOIN lv_templates t ON t.k = n % 1000
ON CONFLICT DO NOTHING;

COMMIT;
ANALYZE "FaceVerifications";
