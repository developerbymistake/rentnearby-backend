// F9: worker crash loop and a poison frame (a picture whose header passes the API but cannot be decoded: assets/poison.jpg, make it with
// tools/make_assets.ps1). Run with the REAL worker (FACE_WORKER_RUNNER=real); the fake runner never decodes. Variant b (fake): FACE_FAKE_FAILURE_RATE=1
// for the crash-loop part, then back to 0 (config/fake_worker.env). inject/f9_crash_loop.sh kills the worker every 20 s for 5 min.
// Pass: a poison row goes to Error after ONE retry (verify.sql 9: Attempt 2 then Error; user sees TryAgain, no try used), never blocks the queue
// (the normal checks mixed in still finish: checks_unfinished == 0), and its frames are deleted (verify.sql 6, 7). poison_not_tryagain == 0.
//   k6 run -e BASE_URL=... -e BASE_RATE=1 -e POISON_PCT=0.05 -e SCENARIO=f9 loadtest/face/f9_poison.js
import { Counter } from 'k6/metrics';
import { bars, iterationUser, baseThresholds } from './lib/common.js';
import { userFlow } from './lib/flow.js';

const rate = Number(__ENV.BASE_RATE);
if (!(rate > 0)) throw new Error('BASE_RATE (checks per second, below worker capacity) is required.');
const run = Number(__ENV.RUN_S || 600);
const poisonNotTryAgain = new Counter('poison_not_tryagain');

export const options = {
  scenarios: {
    checks: { executor: 'constant-arrival-rate', rate: Math.ceil(rate), timeUnit: '1s', duration: `${run}s`, preAllocatedVUs: 300, maxVUs: 5000, exec: 'check', gracefulStop: `${bars.result.final_deadline_seconds}s` },
  },
  thresholds: Object.assign(baseThresholds(), { poison_not_tryagain: ['count==0'] }),
};

export function check() {
  const r = userFlow(iterationUser(), { poisonPct: Number(__ENV.POISON_PCT || 0.05) });
  if (typeof r === 'string' && r.startsWith('poison:') && r !== 'poison:TryAgain') poisonNotTryAgain.add(1);
}
