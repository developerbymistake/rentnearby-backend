// S9 Redis down: the S1 read mix at a lower size while the operator stops Redis for 2 minutes (minute 2 to 4).
// Pass: no 5xx beyond the first second, feed p95 < 250 ms from the database, the breaker event 7203 is logged once per
// opening, and limits still hold (see s12 for the write side).
import { sleep } from 'k6';
import { baseThresholds, feedTime, get, ok, pick, vuUser } from './lib/common.js';

export const options = {
  scenarios: {
    browse: { executor: 'constant-vus', vus: Number(__ENV.USERS || 5000), duration: __ENV.HOLD || '6m' },
  },
  thresholds: Object.assign({ feed_ms: ['p(95)<250'], server_errors: ['count<50'] }, { limit_overshoot: baseThresholds.limit_overshoot }),
};

export default function () {
  const u = vuUser();
  const res = get(u, `/trips/feed?kind=${pick(['plan', 'event'])}`);
  feedTime.add(res.timings.duration);
  ok(res, 'feed');
  ok(get(u, '/social/me'), 'me');
  sleep(5 + Math.random() * 10);
}
