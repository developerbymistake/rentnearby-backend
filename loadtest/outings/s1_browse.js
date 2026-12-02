// S1 steady browse: 20,000 users, think time 30 s, the read mix of 03 section 1, 30 min.
// Pass: feed and page p95 < 60 ms, p99 < 150 ms, errors < 0.1%, no 5xx.
import { sleep } from 'k6';
import { baseThresholds, CITY_KEYS, data, feedTime, get, ok, pageTime, pick, vuUser } from './lib/common.js';

export const options = {
  scenarios: {
    browse: {
      executor: 'ramping-vus',
      startVUs: 0,
      stages: [
        { duration: __ENV.RAMP || '5m', target: Number(__ENV.USERS || 20000) },
        { duration: __ENV.HOLD || '30m', target: Number(__ENV.USERS || 20000) },
        { duration: '1m', target: 0 },
      ],
    },
  },
  thresholds: Object.assign({
    feed_ms: ['p(95)<60', 'p(99)<150'],
    page_ms: ['p(95)<60', 'p(99)<150'],
    http_req_failed: ['rate<0.001'],
  }, baseThresholds),
};

const etags = {};

export default function () {
  const u = vuUser();
  const roll = Math.random();
  if (roll < 0.40) {
    const kind = Math.random() < 0.7 ? 'plan' : 'event';
    const city = CITY_KEYS.length && Math.random() < 0.5 ? `&cityKey=${pick(CITY_KEYS)}` : '';
    const path = `/trips/feed?kind=${kind}${city}`;
    const res = get(u, path, etags[path]);
    feedTime.add(res.timings.duration);
    ok(res, 'feed');
    if (res.headers.Etag) etags[path] = res.headers.Etag;
    const items = data(res);
    const first = items && (items.items || items)[0];
    if (first && Math.random() < 0.6) {
      sleep(2 + Math.random() * 4);
      const page = get(u, `/trips/${first.tripId}`);
      pageTime.add(page.timings.duration);
      ok(page, 'page');
    }
  } else if (roll < 0.55) {
    ok(get(u, '/social/me'), 'me');
  } else if (roll < 0.67) {
    ok(get(u, `/trips/mine?tab=${pick(['mine', 'joined', 'past'])}`), 'mine');
  } else if (roll < 0.77) {
    ok(get(u, '/requests/inbox'), 'inbox');
  } else if (roll < 0.87) {
    ok(get(u, `/notices?tab=${pick(['all', 'requests', 'plans'])}`), 'notices');
  } else if (roll < 0.94) {
    ok(get(u, '/friends'), 'friends');
  } else {
    ok(get(u, '/trips/cities'), 'cities');
  }
  sleep(20 + Math.random() * 20);
}
