// F4: Cloudinary slow (injected delay) and down (inject/f4_cloudinary.sh, window FAULT_FROM_S..FAULT_TO_S from the k6 start, default 120..300).
// Pass: while the store is slow or down the API answers a CLEAN 503 FaceBusy (busy_at_frames, never a 5xx other than the designed 503: server_errors == 0,
// face_other_errors == 0); the app screen is the generic one (busy is final for that attempt, no try used: tries_consumed_on_busy == 0 via CHECK_TRIES=1);
// CloudinaryDeletions drains after recovery (verify.sql 7 falls to 0). Submits during the fault are expected to be refused: busy_at_frames > 0 is the
// proof the fault was really injected; if it stays 0 the injection did not bite and the run proves nothing.
//   k6 run -e BASE_URL=... -e BASE_RATE=1 -e CHECK_TRIES=1 loadtest/face/f4_cloudinary.js
import { bars, iterationUser, baseThresholds, backgroundThresholds } from './lib/common.js';
import { userFlow, backgroundBrowse } from './lib/flow.js';

const rate = Number(__ENV.BASE_RATE);
if (!(rate > 0)) throw new Error('BASE_RATE (checks per second, below worker capacity) is required.');
const run = Number(__ENV.RUN_S || 480);

export const options = {
  scenarios: {
    checks: { executor: 'constant-arrival-rate', rate: Math.ceil(rate), timeUnit: '1s', duration: `${run}s`, preAllocatedVUs: 300, maxVUs: 5000, exec: 'check', gracefulStop: `${bars.result.final_deadline_seconds}s` },
    background: { executor: 'constant-vus', exec: 'background', vus: bars.background_browse.vus, duration: `${run + 120}s` },
  },
  // Submit p95 is NOT gated here: a store timeout legitimately takes up to Face:FrameStoreSeconds before the 503.
  thresholds: Object.assign(baseThresholds({ submit_ms: [] }), backgroundThresholds, { tries_consumed_on_busy: ['count==0'], busy_at_frames: ['count>0'] }),
};

export function check() { userFlow(iterationUser(), { checkTries: __ENV.CHECK_TRIES === '1' }); }
export function background() { backgroundBrowse(); }
