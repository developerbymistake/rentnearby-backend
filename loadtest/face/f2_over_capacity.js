// F2: above capacity (BASE_RATE x multiplier for 5 min) or a spike (SCENARIO=spike: 5x for 60 s between two nominal minutes).
// BASE_RATE = checks per second the worker pool can drain = W / T of EXECUTION_PLAN 4.7, a number the B0 benchmark gives (REQUIRED, no default:
// without it the run would test an invented capacity). With the fake worker: BASE_RATE = FACE_WORKER_COUNT / (FACE_FAKE_LATENCY_MS / 1000).
// Pass: FaceBusy BEFORE the camera session (busy_before_camera > 0, busy_at_frames small), the queue never above QueueMax (inject/sample_queue.sh),
// background feed p95 unchanged, NO try consumed by a busy answer (tries_consumed_on_busy == 0), no duplicate idempotency row (verify.sql 4).
//   k6 run -e BASE_URL=... -e BASE_RATE=1 [-e SCENARIO=spike] loadtest/face/f2_over_capacity.js
import { bars, iterationUser, baseThresholds, backgroundThresholds } from './lib/common.js';
import { userFlow, backgroundBrowse } from './lib/flow.js';

const base = Number(__ENV.BASE_RATE);
if (!(base > 0)) throw new Error('BASE_RATE (checks per second the worker pool can drain) is required: take it from B0 or from workers / fake latency.');
const o = bars.overload;
const spike = __ENV.SCENARIO === 'spike';
const total = spike ? 180 + o.spike_seconds - 60 : o.duration_seconds;

export const options = {
  scenarios: {
    checks: spike
      ? { executor: 'ramping-arrival-rate', startRate: Math.ceil(base), timeUnit: '1s', preAllocatedVUs: 500, maxVUs: 8000, exec: 'check',
          gracefulStop: `${bars.result.final_deadline_seconds}s`,
          stages: [{ target: Math.ceil(base), duration: '60s' }, { target: Math.ceil(base * o.spike_multiplier), duration: '5s' },
                   { target: Math.ceil(base * o.spike_multiplier), duration: `${o.spike_seconds}s` }, { target: Math.ceil(base), duration: '5s' },
                   { target: Math.ceil(base), duration: '60s' }] }
      : { executor: 'constant-arrival-rate', rate: Math.ceil(base * o.rate_multiplier), timeUnit: '1s', duration: `${o.duration_seconds}s`,
          preAllocatedVUs: 500, maxVUs: 8000, exec: 'check', gracefulStop: `${bars.result.final_deadline_seconds}s` },
    background: { executor: 'constant-vus', exec: 'background', vus: bars.background_browse.vus, duration: `${total + 120}s` },
  },
  // FaceBusy is the EXPECTED answer here, so face_other_errors still must be 0; checks_unfinished counts only accepted checks.
  thresholds: Object.assign(baseThresholds({ tries_consumed_on_busy: ['count==0'] }), backgroundThresholds),
};

export function check() { userFlow(iterationUser(), { checkTries: true, retryBusy: 1 }); }
export function background() { backgroundBrowse(); }
