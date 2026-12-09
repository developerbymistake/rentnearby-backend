// F5b: Postgres slow on the claim query (toxiproxy latency between the WORKER and the database) and a connection-pool squeeze (inject/f5b_postgres.sh).
// Pass: non-face routes stay responsive (background feed thresholds hold, bg_errors low), the worker claim loop backs off (read the worker log:
// db backoff lines) and no row is lost: checks_unfinished == 0 and verify.sql 1-3 clean after the fault is lifted. Face submits may be slower while
// the pool is squeezed: submit p95 is NOT gated here, face 503 FaceBusy is allowed.
//   k6 run -e BASE_URL=... -e BASE_RATE=1 loadtest/face/f5b_postgres.js
import { bars, iterationUser, baseThresholds, backgroundThresholds } from './lib/common.js';
import { userFlow, backgroundBrowse } from './lib/flow.js';

const rate = Number(__ENV.BASE_RATE);
if (!(rate > 0)) throw new Error('BASE_RATE (checks per second, below worker capacity) is required.');
const run = Number(__ENV.RUN_S || 600);

export const options = {
  scenarios: {
    checks: { executor: 'constant-arrival-rate', rate: Math.ceil(rate), timeUnit: '1s', duration: `${run}s`, preAllocatedVUs: 300, maxVUs: 5000, exec: 'check', gracefulStop: `${bars.result.final_deadline_seconds}s` },
    background: { executor: 'constant-vus', exec: 'background', vus: bars.background_browse.vus, duration: `${run + 120}s` },
  },
  thresholds: Object.assign(baseThresholds({ submit_ms: [], session_ms: [], poll_ms: [] }), backgroundThresholds),
};

export function check() { userFlow(iterationUser(), {}); }
export function background() { backgroundBrowse(); }
