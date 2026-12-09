// F1: 1k / 5k / 20k users each run ONE photo check, arriving evenly over a window (10 minutes in config), plus the background browse that stands for
// the rest of the API. STAGE=1k|5k|20k (default 1k). One iteration = one user (iterationInTest = user index; seed at least stage users + 2k + 1k).
// Pass (EXECUTION_PLAN F1, bars in config/pass_bars.json): feed p95/p99 hold while it runs; submit p95; only FaceBusy as non-2xx (face_other_errors == 0);
// ZERO lost checks (checks_unfinished == 0, then seed/verify.sql 1-2 on the table); queue drains after arrival ends; no frames left 15 min after
// (verify.sql 6); ttr_s reported (verify.sql 8). All numbers are to-measure proposals, none a result.
//   k6 run -e BASE_URL=https://staging... -e STAGE=5k -e CITY_KEYS=210000001,210000002 loadtest/face/f1_window.js
import { bars, iterationUser, baseThresholds, backgroundThresholds } from './lib/common.js';
import { userFlow, backgroundBrowse } from './lib/flow.js';

const stage = bars.stages[__ENV.STAGE || '1k'];
if (!stage) throw new Error(`STAGE must be one of ${Object.keys(bars.stages).join(', ')}`);
const window = Number(__ENV.WINDOW_S || stage.window_seconds);

export const options = {
  scenarios: {
    checks: {
      executor: 'constant-arrival-rate',
      rate: stage.users,
      timeUnit: `${window}s`,
      duration: `${window}s`,
      preAllocatedVUs: Math.min(stage.max_vus, 500),
      maxVUs: stage.max_vus,
      gracefulStop: `${bars.result.final_deadline_seconds}s`,
      exec: 'check',
    },
    background: {
      executor: 'constant-vus',
      exec: 'background',
      vus: bars.background_browse.vus,
      duration: `${window + 120}s`,
    },
  },
  thresholds: Object.assign(baseThresholds(), backgroundThresholds),
};

export function check() { userFlow(iterationUser(), {}); }
export function background() { backgroundBrowse(); }
