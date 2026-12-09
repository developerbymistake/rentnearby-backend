// Soak: a steady nominal arrival for a long run (config soak.users_per_hour, soak.duration; the length is an owner decision). Same flow and thresholds as F1.
// Watch at hour 1 and at the end (operator): worker and API RSS (`docker stats --no-stream`), leftover frames (seed/verify.sql 6), CloudinaryDeletions
// pending (verify.sql 7), queue depth (inject/sample_queue.sh), Redis memory (`INFO memory`, noeviction). Pass: no growth trend in those, thresholds hold for the whole run.
// Needs users_per_hour x hours <= the seeded flow users (each user runs once per run).
//   k6 run -e BASE_URL=... -e CITY_KEYS=... [-e SOAK=4h] loadtest/face/soak.js
import { bars, iterationUser, baseThresholds, backgroundThresholds } from './lib/common.js';
import { userFlow, backgroundBrowse } from './lib/flow.js';

const duration = __ENV.SOAK || bars.soak.duration;

export const options = {
  scenarios: {
    checks: { executor: 'constant-arrival-rate', rate: bars.soak.users_per_hour, timeUnit: '1h', duration, preAllocatedVUs: 200, maxVUs: 3000, exec: 'check', gracefulStop: `${bars.result.final_deadline_seconds}s` },
    background: { executor: 'constant-vus', exec: 'background', vus: bars.background_browse.vus, duration },
  },
  thresholds: Object.assign(baseThresholds(), backgroundThresholds),
};

export function check() { userFlow(iterationUser(), {}); }
export function background() { backgroundBrowse(); }
