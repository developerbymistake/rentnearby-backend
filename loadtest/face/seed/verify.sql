-- After-run proof for F1-F5b, F8, F9 (read-only). STAGING ONLY. NOT RUN.
-- Run:   psql "$STAGING_DB" -v since="'2026-12-12 10:00:00+00'" -f verify.sql        (since = start of the k6 run, UTC)
-- "Lost" = a row still Queued or Running when the queue is idle, or a Running row older than Face:Worker:StaleRunningSeconds. Read the answers with
-- the pass bars of EXECUTION_PLAN section 5; none of the expected values below is a measurement.

\echo '1. checks by state since the run (expect: no Queued/Running once the queue drained; Error only where F3/F9 injected)'
SELECT "State", count(*) FROM "FaceChecks" WHERE "CreatedAt" >= :since AND "UserId" IN (SELECT "Id" FROM "Users" WHERE "Username" LIKE 'lf\_%') GROUP BY 1 ORDER BY 1;

\echo '2. queue now (Queued, Running, oldest Queued age in seconds)'
SELECT count(*) FILTER (WHERE "State" = 'Queued') AS queued, count(*) FILTER (WHERE "State" = 'Running') AS running,
       coalesce(max(extract(epoch FROM now() - "CreatedAt")) FILTER (WHERE "State" = 'Queued'), 0)::int AS oldest_queued_s
FROM "FaceChecks";

\echo '3. stale Running rows (expect 0)'
SELECT count(*) AS stale_running FROM "FaceChecks" WHERE "State" = 'Running' AND "StartedAt" < now() - interval '10 minutes';

\echo '4. duplicate rows per idempotency key (expect 0 rows: the unique index ux_facechecks_user_key makes it impossible, this proves it)'
SELECT "UserId", "IdempotencyKey", count(*) FROM "FaceChecks" GROUP BY 1, 2 HAVING count(*) > 1;

\echo '5. tries consumed per user in the last 24 h above the daily number (expect 0 rows; Error and Retake do not count)'
SELECT "UserId", count(*) AS tries FROM "FaceChecks" WHERE "CreatedAt" >= now() - interval '24 hours' AND "State" NOT IN ('Error', 'Retake')
GROUP BY 1 HAVING count(*) > 3;

\echo '6. temporary frames left 15 minutes after the end (expect 0): rows that are not AwaitingAdmin but still hold frame paths'
SELECT "State", count(*) AS rows_with_frames, coalesce(sum(cardinality("FramePaths")), 0) AS frames
FROM "FaceChecks" WHERE "State" NOT IN ('AwaitingAdmin', 'Queued', 'Running') AND cardinality("FramePaths") > 0 AND "FinishedAt" < now() - interval '15 minutes' GROUP BY 1;

\echo '7. Cloudinary deletions pending (expect a number that falls to 0 after recovery)'
SELECT count(*) AS pending FROM "CloudinaryDeletions";

\echo '8. time to result in seconds from CreatedAt to FinishedAt, by outcome (REPORTED, gated only if pass_bars.json sets a number)'
SELECT "State", count(*), round(percentile_cont(0.5) WITHIN GROUP (ORDER BY extract(epoch FROM "FinishedAt" - "CreatedAt"))::numeric, 1) AS p50_s,
       round(percentile_cont(0.95) WITHIN GROUP (ORDER BY extract(epoch FROM "FinishedAt" - "CreatedAt"))::numeric, 1) AS p95_s,
       round(percentile_cont(0.99) WITHIN GROUP (ORDER BY extract(epoch FROM "FinishedAt" - "CreatedAt"))::numeric, 1) AS p99_s
FROM "FaceChecks" WHERE "CreatedAt" >= :since AND "FinishedAt" IS NOT NULL GROUP BY 1;

\echo '9. attempts used (Attempt column): retried rows (F3, F9)'
SELECT "Attempt", "State", count(*) FROM "FaceChecks" WHERE "CreatedAt" >= :since GROUP BY 1, 2 ORDER BY 1, 2;
