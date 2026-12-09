// F8: abuse. SCENARIO=device|ip|replay|oversized|repeatkey|badrequests (default: all except verified, one after the other; verified needs the seed with -v verified=N). Every case must be refused in Redis, the
// API or Traefik BEFORE any model runs; abuse counters must show in the API log; never a 5xx. Limits under test come from config limits_under_test
// (must equal the staging Face:* values). Run it on its own (it uses real limit buckets: tries, device, IP, bad-request counters last up to 24 h in
// Redis, so re-seed users or flush the face:* keys of the test users between runs, or the second run judges the first run's counters).
//   device      N accounts, ONE device id: accepted submits <= DevicePer24Hours
//   ip          one source address creates sessions for many users: sessions that open <= IpPerHour (Traefik may refuse earlier: counted as refused)
//   replay      same nonce submitted again under a new key: never a second 202, no second row
//   oversized   a body above the cap: 413 (bare status) or an edge refusal, never accepted, never 5xx
//   repeatkey   the same Idempotency-Key many times in parallel: exactly ONE checkId
//   badrequests garbage frames repeatedly: 429 TooManyRequests appears after BadRequestsPerHour
//   k6 run -e BASE_URL=... -e SCENARIO=device loadtest/face/f8_abuse.js      (use -e VERIFIED_START=... only if the seed has verified users)
import http from 'k6/http';
import exec from 'k6/execution';
import { sleep } from 'k6';
import { Counter } from 'k6/metrics';
import { bars, API, flowUser, verifiedUser, body, errType, note } from './lib/common.js';
import { frames, multipart, metaFor, openSession, submitFrames } from './lib/flow.js';

const L = bars.limits_under_test;
const A = bars.abuse;
const which = __ENV.SCENARIO || 'all';
const on = (name) => which === 'all' || which === name;

const deviceAccepted = new Counter('abuse_device_accepted');
const ipOpened = new Counter('abuse_ip_sessions_opened');
const ipRefused = new Counter('abuse_ip_refused');
const replayAccepted = new Counter('abuse_replay_accepted');
const oversizedAccepted = new Counter('abuse_oversized_accepted');
const oversizedRefused = new Counter('abuse_oversized_refused');
const keyViolations = new Counter('abuse_key_violations');
const badAfterLimit = new Counter('abuse_bad_after_limit_not_429');
const alreadyVerifiedOk = new Counter('abuse_verified_not_409');
const unexpected = new Counter('abuse_unexpected');

const sc = {};
if (on('device')) sc.device = { executor: 'per-vu-iterations', vus: A.device_accounts, iterations: 1, exec: 'device', maxDuration: '10m', startTime: '0s' };
if (on('ip')) sc.ip = { executor: 'shared-iterations', vus: 20, iterations: A.ip_flood_requests, exec: 'ip', maxDuration: '10m', startTime: which === 'all' ? '2m' : '0s' };
if (on('replay')) sc.replay = { executor: 'per-vu-iterations', vus: 10, iterations: 1, exec: 'replay', maxDuration: '5m', startTime: which === 'all' ? '4m' : '0s' };
if (on('oversized')) sc.oversized = { executor: 'per-vu-iterations', vus: 5, iterations: 1, exec: 'oversized', maxDuration: '5m', startTime: which === 'all' ? '5m' : '0s' };
if (on('repeatkey')) sc.repeatkey = { executor: 'per-vu-iterations', vus: 5, iterations: 1, exec: 'repeatkey', maxDuration: '5m', startTime: which === 'all' ? '6m' : '0s' };
if (on('badrequests')) sc.badrequests = { executor: 'per-vu-iterations', vus: 5, iterations: 1, exec: 'badrequests', maxDuration: '10m', startTime: which === 'all' ? '7m' : '0s' };
if (which === 'verified') sc.verified = { executor: 'per-vu-iterations', vus: 5, iterations: 1, exec: 'verified', maxDuration: '5m', startTime: '0s' };

export const options = {
  scenarios: sc,
  thresholds: {
    server_errors: ['count==0'],
    abuse_unexpected: ['count==0'],
    abuse_device_accepted: [`count<=${L.device_per_24h}`],
    abuse_ip_sessions_opened: [`count<=${L.ip_per_hour}`],
    abuse_replay_accepted: ['count==0'],
    abuse_oversized_accepted: ['count==0'],
    abuse_key_violations: ['count==0'],
    abuse_bad_after_limit_not_429: ['count==0'],
    abuse_verified_not_409: ['count==0'],
  },
};

export function device() {
  const u = flowUser(__VU - 1);
  const deviceId = __ENV.ABUSE_DEVICE || 'lf-abuse-shared-device';
  const s = openSession(u, deviceId);
  if (s.status !== 200) { if (s.status !== 429 && s.status !== 503) unexpected.add(1); return; }
  const session = body(s);
  const r = submitFrames(u, session.sessionId, 1, frames, metaFor(session, deviceId));
  if (r.status === 202) deviceAccepted.add(1);
  else if (r.status !== 429 && r.status !== 503) unexpected.add(1);
}

export function ip() {
  const u = flowUser(1000 + exec.scenario.iterationInTest);
  const s = openSession(u, `lf-ip-${exec.scenario.iterationInTest}`);
  if (s.status === 200) ipOpened.add(1);
  else if (s.status === 429 || s.status === 503) ipRefused.add(1);
  else unexpected.add(1);
}

export function replay() {
  const u = flowUser(2000 + __VU);
  const deviceId = `lf-replay-${__VU}`;
  const s = openSession(u, deviceId);
  if (s.status !== 200) { unexpected.add(1); return; }
  const session = body(s);
  const first = submitFrames(u, session.sessionId, 1, frames, metaFor(session, deviceId));
  if (first.status !== 202) { unexpected.add(1); return; }
  const meta = metaFor(session, deviceId); // SAME nonce, new attempt number = a different key: must not make a second check
  const second = submitFrames(u, session.sessionId, 2, frames, meta);
  if (second.status === 202) replayAccepted.add(1);
  else if (second.status !== 409 && second.status !== 429 && second.status !== 503) unexpected.add(1);
}

export function oversized() {
  const u = flowUser(3000 + __VU);
  const junk = new Uint8Array(A.oversized_bytes);
  junk[0] = 0xff; junk[1] = 0xd8; junk[2] = 0xff;
  const m = multipart([junk.buffer, junk.buffer.slice(0, 1000), junk.buffer.slice(0, 1000)], { nonce: 'x' });
  const res = http.post(`${API}/face/sessions/${'00000000-0000-4000-8000-000000000000'}/frames`, m.buffer, {
    headers: { Authorization: `Bearer ${u.token}`, 'Content-Type': m.contentType, 'Idempotency-Key': '00000000-0000-4000-8000-000000000000:1' },
    responseCallback: http.expectedStatuses({ min: 200, max: 499 }, 503),
  });
  note(res);
  if (res.status === 202) oversizedAccepted.add(1);
  else if (res.status === 413 || res.status === 400 || res.status === 409 || res.status === 429 || res.status === 503) oversizedRefused.add(1);
  else unexpected.add(1);
}

export function repeatkey() {
  const u = flowUser(4000 + __VU);
  const deviceId = `lf-rk-${__VU}`;
  const s = openSession(u, deviceId);
  if (s.status !== 200) { unexpected.add(1); return; }
  const session = body(s);
  const key = `${session.sessionId}:1`;
  const m = multipart(frames, metaFor(session, deviceId));
  const reqs = [];
  for (let i = 0; i < A.repeat_key_requests; i++) {
    reqs.push(['POST', `${API}/face/sessions/${session.sessionId}/frames`, m.buffer, {
      headers: { Authorization: `Bearer ${u.token}`, 'Content-Type': m.contentType, 'Idempotency-Key': key },
      responseCallback: http.expectedStatuses({ min: 200, max: 499 }, 503),
    }]);
  }
  const ids = new Set();
  for (const r of http.batch(reqs)) {
    note(r);
    if (r.status === 202) ids.add(r.json('data.checkId'));
    else if (r.status !== 503 && r.status !== 409 && r.status !== 429) unexpected.add(1);
  }
  if (ids.size > 1) keyViolations.add(1); // more than one checkId for one key
}

export function badrequests() {
  const u = flowUser(5000 + __VU);
  const deviceId = `lf-bad-${__VU}`;
  const s = openSession(u, deviceId);
  if (s.status !== 200) { unexpected.add(1); return; }
  const session = body(s);
  const garbage = new Uint8Array(2000).buffer; // not a JPEG: FaceFramesInvalid, counted per user per hour
  for (let i = 0; i < L.bad_requests_per_hour + 3; i++) {
    const r = submitFrames(u, session.sessionId, 1 + (i % 9), [garbage, garbage, garbage], metaFor(session, deviceId), `${session.sessionId}:${1 + (i % 9)}`);
    if (i >= L.bad_requests_per_hour + 1 && r.status !== 429) badAfterLimit.add(1);
    sleep(0.2);
  }
}

// Verified users must be refused (409 FaceAlreadyVerified) before anything is stored. Needs the seed with -v verified=N.
export function verified() {
  const u = verifiedUser(__VU);
  const r = openSession(u, `lf-ver-${__VU}`);
  if (r.status !== 409 || errType(r) !== 'FaceAlreadyVerified') alreadyVerifiedOk.add(1);
}
