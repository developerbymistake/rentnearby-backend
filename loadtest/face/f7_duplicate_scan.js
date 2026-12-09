// F7: duplicate scan at 100k and 1M stored vectors. The scan runs INSIDE the worker (FaceEmbeddingIndexService, budget Face:DuplicateScanBudgetMs, reload
// every Face:DuplicateReloadSeconds, cap Face:DuplicateMaxVectors), so k6 cannot call it: this script runs a modest number of REAL checks while the
// table holds the seeded vectors, and the numbers are read where they are written (worker log: duplicate scan time and index size; container memory).
// Needs the REAL worker (FACE_WORKER_RUNNER=real) and real pictures for these users (README, "Real-model runs"): the fake runner never scans.
// Steps: seed/seed_vectors.sql -v vectors=100000 ... wait one reload (60 s) or restart the worker, run this, record, clean up, repeat for 1,000,000.
// Pass (config duplicate_scan): one query within the B0 budget (null until B0: REPORTED from the worker log), memory within the worker limit
// (docker stats during the run), checks still finish (checks_unfinished == 0), ttr_s reported.
//   k6 run -e BASE_URL=... loadtest/face/f7_duplicate_scan.js
import { bars, iterationUser, baseThresholds } from './lib/common.js';
import { userFlow } from './lib/flow.js';

const n = Number(__ENV.SUBMITS || bars.duplicate_scan.submits);

export const options = {
  scenarios: {
    checks: { executor: 'shared-iterations', vus: Number(__ENV.VUS || 10), iterations: n, maxDuration: `${bars.result.final_deadline_seconds + 600}s`, exec: 'check', gracefulStop: `${bars.result.final_deadline_seconds}s` },
  },
  thresholds: baseThresholds({ dropped_iterations: [] }),
};

export function check() { userFlow(iterationUser(), { cameraSeconds: 1 }); }
