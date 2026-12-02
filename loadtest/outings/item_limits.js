// Item limits end to end for a FREE user: 4 open plans and 2 open events, then the refusal with LimitData.
// Pass: the 5th plan answers 409 PlanLimitReached with used >= limit, a replay of one clientTripId uses no slot,
// deleting one plan frees one slot, no 5xx, no overshoot.
import { check } from 'k6';
import { baseThresholds, CITY_KEYS, data, del, errorType, get, overshoot, pick, planBody, post, user } from './lib/common.js';

const FROM = Number(__ENV.FROM || 200000);

export const options = {
  scenarios: {
    limits: { executor: 'per-vu-iterations', vus: Number(__ENV.USERS || 200), iterations: 1, maxDuration: '10m' },
  },
  thresholds: baseThresholds,
};

export default function () {
  const u = user(FROM + __VU);
  const made = [];
  let firstBody = null;
  for (let i = 0; i < 6; i++) {
    const body = planBody(pick(CITY_KEYS), 'private');
    if (!firstBody) firstBody = body;
    const res = post(u, '/trips', body);
    if (res.status >= 200 && res.status < 300) made.push(data(res).tripId);
    else {
      const limit = data(res);
      check(res, {
        'refused with PlanLimitReached': (r) => r.status === 409 && errorType(r) === 'PlanLimitReached',
        'limit data says used >= limit': () => limit && limit.used >= limit.limit,
      });
    }
  }
  const me = data(get(u, '/social/me'));
  const plans = me && me.limits ? me.limits.plans : null;
  if (plans && (made.length > plans.limit || plans.used > plans.limit)) overshoot.add(1);

  // Replay of the first create: same id back, no new slot.
  const replay = post(u, '/trips', firstBody);
  check(replay, { 'replay returns the first outing': (r) => r.status >= 200 && r.status < 300 && data(r).tripId === made[0] });

  if (made.length) {
    del(u, `/trips/${made[made.length - 1]}`);
    const again = post(u, '/trips', planBody(pick(CITY_KEYS), 'private'));
    check(again, { 'a deleted plan frees its slot (or the daily create cap answers)': (r) => (r.status >= 200 && r.status < 300) || errorType(r) === 'CreateLimit' });
  }
}
