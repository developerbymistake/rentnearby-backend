// Shared helpers of the face load scripts (k6). Layout copied from loadtest/outings/lib/common.js. NOT RUN by an agent; see README.md.
// Pass bars are read from config/pass_bars.json (every value to-measure): never write a number into a script.
import http from 'k6/http';
import { check } from 'k6';
import exec from 'k6/execution';
import { SharedArray } from 'k6/data';
import { Counter, Trend } from 'k6/metrics';

export const BASE = (__ENV.BASE_URL || 'https://staging.example.invalid').replace(/\/$/, '');
export const API = `${BASE}/api/v1`;

export const bars = JSON.parse(open(__ENV.BARS || '../config/pass_bars.json'));
export const tokens = new SharedArray('tokens', () => JSON.parse(open(__ENV.TOKENS || '../tokens.json')));

// Users: flows take tokens from the start; the top block is Verified users, the block under it feeds the background browse.
const VERIFIED = bars.users.verified_reserved;
const BG = bars.users.background_reserved;
export const flowPool = Math.max(1, tokens.length - VERIFIED - BG);

export const CITY_KEYS = (__ENV.CITY_KEYS || '').split(',').filter((x) => x).map(Number);

// Counters and trends. "busy" = 503 FaceBusy/FaceDisabled with Retry-After, the ONLY non-2xx the pass bars allow in F1.
export const busyBeforeCamera = new Counter('busy_before_camera');
export const busyAtFrames = new Counter('busy_at_frames');
export const accepted = new Counter('checks_accepted');
export const finalised = new Counter('checks_final');
export const unfinished = new Counter('checks_unfinished');       // not final at the final deadline = a lost check as seen from outside
export const ceilingReached = new Counter('poll_ceiling_reached'); // the app would show "Checking, we will notify you"
export const idemMismatch = new Counter('idem_mismatch');
export const otherFaceErrors = new Counter('face_other_errors');   // anything that is neither 2xx nor FaceBusy/FaceDisabled
export const serverErrors = new Counter('server_errors');          // any 5xx on any route
export const triesConsumedOnBusy = new Counter('tries_consumed_on_busy');
export const wrong404 = new Counter('poll_wrong_404');
export const sessionTime = new Trend('session_ms', true);
export const submitTime = new Trend('submit_ms', true);
export const pollTime = new Trend('poll_ms', true);
export const feedTime = new Trend('feed_ms', true);
export const ttr = new Trend('ttr_s');                              // accepted -> final state, seconds

export function flowUser(i) { return tokens[(Number(__ENV.USER_FROM || 0) + i) % flowPool]; }
export function bgUser(vu) { return tokens[flowPool + (vu % BG)]; }
export function verifiedUser(i) { return tokens[tokens.length - 1 - (i % VERIFIED)]; }
export function iterationUser() { return flowUser(exec.scenario.iterationInTest); }

export function headers(u, extra) {
  return Object.assign({ Authorization: `Bearer ${u.token}`, 'Content-Type': 'application/json', 'X-App-Version': 'loadtest' }, extra || {});
}

export function tagOf(path) {
  return path.split('?')[0].replace(/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/gi, ':id');
}

export function note(res) {
  if (res.status >= 500 && res.status !== 503) serverErrors.add(1);
  return res;
}

export function get(u, path, token) {
  const h = headers(u);
  if (token) h.Authorization = `Bearer ${token}`;
  return note(http.get(`${API}${path}`, { headers: h, tags: { name: `GET ${tagOf(path)}` }, responseCallback: http.expectedStatuses({ min: 200, max: 499 }, 503) }));
}

export function postJson(u, path, body) {
  return note(http.post(`${API}${path}`, body === undefined ? null : JSON.stringify(body), { headers: headers(u), tags: { name: `POST ${tagOf(path)}` }, responseCallback: http.expectedStatuses({ min: 200, max: 499 }, 503) }));
}

export function errType(res) { try { return res.json('error.type'); } catch (_) { return null; } }
export function body(res) { try { return res.json('data'); } catch (_) { return null; } }
export function retryAfter(res) {
  const h = res.headers['Retry-After'];
  const n = h ? Number(h) : NaN;
  return Number.isFinite(n) ? n : (body(res) && body(res).retryAfterSeconds) || bars.result.poll_max_seconds;
}
export function isBusy(res) { return res.status === 503 && ['FaceBusy', 'FaceDisabled'].includes(errType(res)); }

export function uuid() {
  return 'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, (c) => {
    const r = (Math.random() * 16) | 0;
    return (c === 'x' ? r : (r & 0x3) | 0x8).toString(16);
  });
}

export function ok(res, name) {
  return check(res, { [name || 'status 2xx or 304']: (r) => (r.status >= 200 && r.status < 300) || r.status === 304 });
}

// Thresholds every face script shares. A bar whose config value is null is REPORTED only (no threshold), never invented here.
export function baseThresholds(extra) {
  const t = {
    server_errors: ['count==0'],
    face_other_errors: ['count==0'],
    checks_unfinished: ['count==0'],
    idem_mismatch: ['count==0'],
    dropped_iterations: ['count==0'],
    submit_ms: [`p(95)<${bars.api.submit_p95_ms}`],
    session_ms: [`p(95)<${bars.api.session_p95_ms}`],
    poll_ms: [`p(95)<${bars.api.poll_p95_ms}`],
  };
  if (bars.result.ttr_p95_seconds != null) t.ttr_s = [`p(95)<${bars.result.ttr_p95_seconds}`].concat(bars.result.ttr_p99_seconds != null ? [`p(99)<${bars.result.ttr_p99_seconds}`] : []);
  return Object.assign(t, extra || {});
}

// Background reads that stand for the rest of the API while faces are checked (feed p95/p99 as in outings S1).
export const backgroundThresholds = {
  feed_ms: [`p(95)<${bars.api.feed_p95_ms}`, `p(99)<${bars.api.feed_p99_ms}`],
  bg_errors: [`rate<${bars.api.non_face_error_rate}`],
};
