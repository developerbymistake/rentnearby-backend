// S11 hot outing: ONE public plan, thousands of users ask to join at the same moment (a shared link in a big group).
// Pass: at most 50 Waiting requests on the outing, the rest answered 409 TripRequestsFull / TripFull or 429 from the
// gate (30 per 10 s), refused writes never exhaust the request pool (no 5xx, feed p95 of a parallel S1 unchanged).
import { Counter } from 'k6/metrics';
import { baseThresholds, data, errorType, get, overshoot, user } from './lib/common.js';
import { createPlan, requestJoin } from './lib/flows.js';

const waiting = new Counter('hot_requested');
const gate = new Counter('hot_gate_429');
const full = new Counter('hot_full_409');
const FROM = Number(__ENV.FROM || 180000);

export const options = {
  scenarios: {
    rush: { executor: 'per-vu-iterations', vus: Number(__ENV.USERS || 3000), iterations: 1, maxDuration: '5m' },
  },
  thresholds: baseThresholds,
};

export function setup() {
  const owner = user(FROM);
  const made = createPlan(owner, 'public');
  return { tripId: made ? made.tripId : null };
}

export default function (ctx) {
  if (!ctx.tripId) return;
  const res = requestJoin(user(FROM + __VU), ctx.tripId);
  if (res.status === 202 || res.status === 200) waiting.add(1);
  else if (res.status === 429) gate.add(1);
  else if (res.status === 409 && ['TripRequestsFull', 'TripFull'].indexOf(errorType(res)) >= 0) full.add(1);
}

export function teardown(ctx) {
  if (!ctx.tripId) return;
  const rows = data(get(user(FROM), `/trips/${ctx.tripId}/join-requests?limit=50`));
  const count = ((rows && (rows.items || rows)) || []).length;
  const next = rows && rows.nextCursor;
  if (count > 50 || next) overshoot.add(1);
}
