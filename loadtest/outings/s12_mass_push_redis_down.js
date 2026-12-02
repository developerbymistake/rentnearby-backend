// S12 mass push open with Redis stopped: the operator stops Redis, then every user opens the app within one minute
// (as after the 07:00 digest) and a part of them hammer a write route.
// Pass: every write route still refuses a flood (the per-instance bucket answers while the breaker is open: a user
// gets at most about 30 attempts a minute per API instance), no 5xx beyond the first second, event 7208 logged once.
import { sleep } from 'k6';
import { Counter } from 'k6/metrics';
import { baseThresholds, CITY_KEYS, get, ok, overshoot, pick, planBody, post, user } from './lib/common.js';

const passed = new Counter('flood_passed');
const FROM = Number(__ENV.FROM || 190000);
const ATTEMPTS_PER_MINUTE = 30;

export const options = {
  scenarios: {
    open: { executor: 'ramping-vus', startVUs: 0, stages: [{ duration: '1m', target: Number(__ENV.USERS || 20000) }, { duration: '2m', target: Number(__ENV.USERS || 20000) }], exec: 'open' },
    flood: { executor: 'constant-vus', vus: Number(__ENV.FLOODERS || 200), duration: '3m', exec: 'flood' },
  },
  thresholds: Object.assign({ server_errors: ['count<50'] }, { limit_overshoot: baseThresholds.limit_overshoot }),
};

export function open() {
  const u = user(__VU);
  ok(get(u, '/social/me'), 'me');
  ok(get(u, '/trips/feed?kind=plan'), 'feed');
  sleep(20 + Math.random() * 20);
}

let minute = 0;
let inMinute = 0;

export function flood() {
  const u = user(FROM + __VU);
  const now = Math.floor(Date.now() / 60000);
  if (now !== minute) { minute = now; inMinute = 0; }
  // A valid create: the first four make plans, every later one is refused by the plan limit (409) and still costs
  // its attempt permit, which is the wall under test.
  const res = post(u, '/trips', planBody(pick(CITY_KEYS), 'private'));
  if (res.status !== 429) {
    passed.add(1);
    inMinute++;
    // Bucket refill allows a little above the number inside one wall-clock minute; twice the number is a real miss.
    if (inMinute > ATTEMPTS_PER_MINUTE * 2) overshoot.add(1);
  }
}
