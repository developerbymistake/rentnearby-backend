// S5 limit race: each user fires 10 parallel creates. A free user may hold 4 open plans and 2 open events.
// Pass: zero users above their limit (checked from /social/me after the burst), zero 5xx.
// Uses users that own NO seeded plan: pass FROM above the seeded owners (seed.sql: owners are 1..plans+events).
import http from 'k6/http';
import { API, baseThresholds, CITY_KEYS, data, get, headers, overshoot, pick, planBody, serverErrors, user } from './lib/common.js';

const FROM = Number(__ENV.FROM || 150000);

export const options = {
  scenarios: {
    race: { executor: 'per-vu-iterations', vus: Number(__ENV.USERS || 5000), iterations: 1, maxDuration: '20m' },
  },
  thresholds: baseThresholds,
};

export default function () {
  const u = user(FROM + __VU);
  const batch = [];
  for (let i = 0; i < 10; i++) {
    batch.push(['POST', `${API}/trips`, JSON.stringify(planBody(pick(CITY_KEYS), 'private')), { headers: headers(u), tags: { name: 'POST /trips' } }]);
  }
  for (const res of http.batch(batch)) if (res.status >= 500) serverErrors.add(1);

  const me = data(get(u, '/social/me'));
  if (me && me.limits && me.limits.plans && me.limits.plans.used > me.limits.plans.limit) overshoot.add(1);
}
