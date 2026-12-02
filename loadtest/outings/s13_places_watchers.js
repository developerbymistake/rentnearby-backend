// S13 places edits with watchers: the owner saves the places of ONE plan 40 times in a row while 50 sockets watch
// the outing (hub method WatchOuting).
// Pass: 40 saves give at most 1 "PlanChanged {scope: places}" hint per 5 s to a watcher (coalesced), no 5xx.
// The watchers must be members: setup() uses a friends-visibility plan and the seeded friend chain is only one hop, so
// the watchers are the owner (many sockets are capped at 5) and his friend; raise WATCHERS only after seeding members.
import { sleep } from 'k6';
import { Counter } from 'k6/metrics';
import { baseThresholds, CITY_KEYS, data, get, overshoot, user } from './lib/common.js';
import { createPlan, friendJoin, savePlaces } from './lib/flows.js';
import { hub } from './lib/signalr.js';

const hints = new Counter('places_hints');
const FROM = Number(__ENV.FROM || 195000);
const SAVES = 40;
const WINDOW_S = Number(__ENV.SAVE_SECONDS || 40);

export const options = {
  scenarios: {
    watchers: { executor: 'per-vu-iterations', vus: Number(__ENV.WATCHERS || 6), iterations: 1, exec: 'watch', maxDuration: '3m' },
    owner: { executor: 'per-vu-iterations', vus: 1, iterations: 1, exec: 'edit', startTime: '10s', maxDuration: '3m' },
  },
  thresholds: baseThresholds,
};

export function setup() {
  const owner = user(FROM);
  const made = createPlan(owner, 'friends');
  if (!made) return { tripId: null };
  friendJoin(user(FROM + 1), made.tripId);
  const cityKey = made.city ? made.city.key : CITY_KEYS[0];
  const spots = data(get(owner, `/trips/cities/${cityKey}/spots`));
  const ids = ((spots && (spots.items || spots.spots || spots)) || []).slice(0, 6).map((s) => s.spotId || s.id);
  return { tripId: made.tripId, spotIds: ids };
}

export function watch(ctx) {
  if (!ctx.tripId) return;
  let seen = 0;
  // Even VUs are the owner, odd ones his friend (both are members; at most 5 sockets per user stay open).
  hub(user(FROM + (__VU % 2)), WINDOW_S + 30, (api) => api.invoke('WatchOuting', [ctx.tripId]), (name, args) => {
    if (name === 'PlanChanged' && args && args[0] && args[0].scope === 'places') { seen++; hints.add(1); }
  });
  // 1 per 5 s over the save window, plus the trailing one.
  if (seen > Math.ceil(WINDOW_S / 5) + 1) overshoot.add(1);
}

export function edit(ctx) {
  if (!ctx.tripId || !ctx.spotIds.length) return;
  const owner = user(FROM);
  let version = 0;
  for (let i = 0; i < SAVES; i++) {
    const order = i % 2 === 0 ? ctx.spotIds : ctx.spotIds.slice().reverse();
    const res = savePlaces(owner, ctx.tripId, version, order);
    const saved = data(res);
    if (saved && saved.version !== undefined) version = saved.version;
    sleep(WINDOW_S / SAVES);
  }
}
