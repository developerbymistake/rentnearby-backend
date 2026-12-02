// S7 friend request flood: 2,000 users each send 20 friend requests per second.
// Pass: the flood is refused with 429 (attempt permit, then the daily quota), refusals answer fast (p95 < 50 ms at
// the API; the plan asks 10 ms server time), and no user sends more than his daily number.
import { Counter, Trend } from 'k6/metrics';
import { baseThresholds, overshoot, post, user, uuid } from './lib/common.js';

const refusedTime = new Trend('friend_refused_ms', true);
const sent = new Counter('friend_sent');
const FROM = Number(__ENV.FROM || 170000);
const DAILY_MAX = Number(__ENV.DAILY_MAX || 10);   // Plus number; a free user has 2

export const options = {
  scenarios: {
    flood: { executor: 'constant-vus', vus: Number(__ENV.USERS || 2000), duration: __ENV.HOLD || '2m' },
  },
  thresholds: Object.assign({ friend_refused_ms: ['p(95)<50'] }, baseThresholds),
};

const mine = {};

export default function () {
  const u = user(FROM + __VU);
  const target = user(FROM + 5000 + Math.floor(Math.random() * 20000));
  const res = post(u, '/friends/requests', { toUserId: target.userId, clientRequestId: uuid(), source: 'search' });
  if (res.status >= 200 && res.status < 300) {
    sent.add(1);
    mine[__VU] = (mine[__VU] || 0) + 1;
    if (mine[__VU] > DAILY_MAX) overshoot.add(1);
  } else if (res.status === 429) {
    refusedTime.add(res.timings.duration);
  }
}
