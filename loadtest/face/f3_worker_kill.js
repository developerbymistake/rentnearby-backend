// F3: nominal arrival while the operator kills ONE worker mid-run and later the WHOLE worker container (inject/f3_kill_worker.sh, times from
// config fault.worker_kill_at_seconds / worker_container_kill_at_seconds, counted from the k6 start). Same flow and thresholds as F1.
// Pass: stale Running row re-queued once (verify.sql 3, 9: Attempt 2), no double decision (verify.sql 4; one FaceVerifications row per user, one notice
// per check key), no orphan frame after the sweeper (verify.sql 6), queue resumes on restart (checks_unfinished == 0 after the final deadline).
//   k6 run -e BASE_URL=... -e BASE_RATE=1 loadtest/face/f3_worker_kill.js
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
  thresholds: Object.assign(baseThresholds(), backgroundThresholds),
};

export function setup() {
  console.log(`F3 inject plan: kill one worker at ${bars.fault.worker_kill_at_seconds}s, the whole worker container at ${bars.fault.worker_container_kill_at_seconds}s (start it again after the stale timeout), measured from now.`);
}
export function check() { userFlow(iterationUser(), {}); }
export function background() { backgroundBrowse(); }
