-- F6: the REAL admin list and detail statements (RentNearBy.Infrastructure/Services/FaceAdmin/FaceAdminSql.cs: PendingFirstSql, PendingAfterSql, DetailSql,
-- DeviceAccountsSql) with EXPLAIN. STAGING ONLY, read-only. NOT RUN. If FaceAdminSql changes, paste the new text here first.
-- Run after seed_review_rows.sql (10,000 rows):  psql "$STAGING_DB" -f explain_f6.sql
-- Pass (EXECUTION_PLAN F6): the list plans use ix_facechecks_review (no Seq Scan on "FaceChecks", no Sort over all rows).
-- WATCH: DeviceAccountsSql reads FaceVerifications.DeviceHash, which has NO index (comment in FaceAdminSql). With 1M vectors (seed_vectors.sql) the detail
-- is a full scan of that table: this file measures it, so a miss on the detail p95 shows its cause.

\set take 21
\echo 'first page'
EXPLAIN (ANALYZE, BUFFERS)
SELECT c."Id", c."UserId", COALESCE(u."Name", '') AS "Name", p."HomeCityName" AS "HomeCity", c."State", c."Decision", c."CreatedAt", c."DecidedAt", c."DuplicateFlag", c."MockLocation", c."MatchScore"
FROM "FaceChecks" c JOIN "Users" u ON u."Id" = c."UserId" LEFT JOIN "UserProfiles" p ON p."UserId" = c."UserId"
WHERE c."State" = 'AwaitingAdmin' ORDER BY c."CreatedAt", c."Id" LIMIT :take;

\echo 'a middle page (keyset after the 5000th row)'
SELECT "CreatedAt" AS at, "Id" AS id FROM "FaceChecks" WHERE "State" = 'AwaitingAdmin' ORDER BY "CreatedAt", "Id" OFFSET 5000 LIMIT 1 \gset
EXPLAIN (ANALYZE, BUFFERS)
SELECT c."Id", c."UserId", COALESCE(u."Name", '') AS "Name", p."HomeCityName" AS "HomeCity", c."State", c."Decision", c."CreatedAt", c."DecidedAt", c."DuplicateFlag", c."MockLocation", c."MatchScore"
FROM "FaceChecks" c JOIN "Users" u ON u."Id" = c."UserId" LEFT JOIN "UserProfiles" p ON p."UserId" = c."UserId"
WHERE c."State" = 'AwaitingAdmin' AND (c."CreatedAt", c."Id") > (:'at', :'id')
ORDER BY c."CreatedAt", c."Id" LIMIT :take;

\echo 'detail by id'
EXPLAIN (ANALYZE, BUFFERS)
SELECT c."Id", c."UserId", COALESCE(u."Name", '') AS "Name", p."HomeCityName" AS "HomeCity", c."State", c."FramePaths"
FROM "FaceChecks" c JOIN "Users" u ON u."Id" = c."UserId" LEFT JOIN "UserProfiles" p ON p."UserId" = c."UserId"
WHERE c."Id" = md5('lr-check-5000')::uuid;

\echo 'device accounts of the detail (unindexed FaceVerifications.DeviceHash)'
EXPLAIN (ANALYZE, BUFFERS)
SELECT count(DISTINCT x."UserId")::int FROM (
  SELECT "UserId" FROM "FaceVerifications" WHERE "DeviceHash" = md5('lr-device-5000')
  UNION
  SELECT "UserId" FROM "FaceChecks" WHERE "State" = 'AwaitingAdmin' AND "DeviceHash" = md5('lr-device-5000')) x;
