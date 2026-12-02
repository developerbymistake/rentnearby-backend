// S6 seat race: public plans with 6 seats, many requests each, the owner accepts all of them in parallel.
// Pass: no outing above its seats (seatsLeft never negative, goingCount <= seats + 1), zero 5xx.
import http from 'k6/http';
import { API, baseThresholds, data, get, headers, overshoot, serverErrors, user } from './lib/common.js';
import { createPlan, page, requestJoin } from './lib/flows.js';

const FROM = Number(__ENV.FROM || 160000);
const ASKERS = Number(__ENV.ASKERS || 40);   // 50 waiting requests is the cap of one outing

export const options = {
  scenarios: {
    race: { executor: 'per-vu-iterations', vus: Number(__ENV.OUTINGS || 500), iterations: 1, maxDuration: '30m' },
  },
  thresholds: baseThresholds,
};

export default function () {
  const base = FROM + __VU * (ASKERS + 1);
  const owner = user(base);
  const made = createPlan(owner, 'public');
  if (!made) return;
  for (let i = 1; i <= ASKERS; i++) requestJoin(user(base + i), made.tripId);

  const list = data(get(owner, `/trips/${made.tripId}/join-requests?limit=50`));
  const rows = (list && (list.items || list)) || [];
  const accepts = rows.map((r) => ['POST', `${API}/trips/join-requests/${r.requestId}/accept`, null, { headers: headers(owner), tags: { name: 'POST /trips/join-requests/:id/accept' } }]);
  for (const res of http.batch(accepts)) if (res.status >= 500) serverErrors.add(1);

  const after = page(owner, made.tripId);
  if (after && (after.seatsLeft < 0 || after.goingCount > after.seats + 1)) overshoot.add(1);
}
