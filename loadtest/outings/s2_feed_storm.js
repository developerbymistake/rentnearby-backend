// S2 feed storm: ramp to 2,000 feed first pages per second in 30 s, hold 5 min.
// Pass: feed p95 < 100 ms, p99 < 250 ms, no 5xx. A miss opens work order S-CACHE.
import { baseThresholds, CITY_KEYS, feedTime, get, pick, user } from './lib/common.js';

export const options = {
  scenarios: {
    storm: {
      executor: 'ramping-arrival-rate',
      startRate: 100,
      timeUnit: '1s',
      preAllocatedVUs: 2000,
      maxVUs: 6000,
      stages: [
        { duration: '30s', target: Number(__ENV.RATE || 2000) },
        { duration: __ENV.HOLD || '5m', target: Number(__ENV.RATE || 2000) },
      ],
    },
  },
  thresholds: Object.assign({ feed_ms: ['p(95)<100', 'p(99)<250'] }, baseThresholds),
};

export default function () {
  // A user is limited to 60 feed reads a minute: spread the calls over all the tokens.
  const u = user(Math.floor(Math.random() * 1e9));
  const city = CITY_KEYS.length && Math.random() < 0.5 ? `&cityKey=${pick(CITY_KEYS)}` : '';
  const res = get(u, `/trips/feed?kind=${Math.random() < 0.7 ? 'plan' : 'event'}${city}`);
  feedTime.add(res.timings.duration);
}
