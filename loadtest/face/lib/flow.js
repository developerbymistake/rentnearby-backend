// The face flow as the app does it: session, camera, frames (202), poll to a final state. NOT RUN by an agent.
// Wire contract: F:/Dhasu/Buddy_resume/face_verify/CONTRACT_B.md section 0 (routes, headers, meta, error types).
import http from 'k6/http';
import { sleep } from 'k6';
import { Rate } from 'k6/metrics';
import {
  API, bars, headers, tagOf, get, postJson, body, errType, isBusy, retryAfter, uuid, ok, note, bgUser, feedTime, CITY_KEYS,
  busyBeforeCamera, busyAtFrames, accepted, finalised, unfinished, ceilingReached, idemMismatch, otherFaceErrors,
  triesConsumedOnBusy, wrong404, sessionTime, submitTime, pollTime, ttr,
} from './common.js';

export const bgErrors = new Rate('bg_errors');

// Pictures: five JPEGs supplied by the operator (assets/README.md). All frames together must stay <= 1 MiB (FaceBodyLimits).
const FRAME_FILES = ['../assets/frame1.jpg', '../assets/frame2.jpg', '../assets/frame3.jpg', '../assets/frame4.jpg', '../assets/frame5.jpg'];
const FRAME_COUNT = Math.min(5, Math.max(3, Number(__ENV.FRAMES || 3)));
export const frames = FRAME_FILES.slice(0, FRAME_COUNT).map((f) => open(f, 'b'));
export const poison = __ENV.POISON === '1' || __ENV.SCENARIO === 'f9' ? open('../assets/poison.jpg', 'b') : null;

function enc(s) {
  const a = new Uint8Array(s.length);
  for (let i = 0; i < s.length; i++) a[i] = s.charCodeAt(i) & 255;
  return a;
}

// multipart/form-data with the same file field repeated (k6's object form cannot repeat a key). Returns { buffer, contentType }.
export function multipart(fileParts, meta) {
  const boundary = `----lf${uuid().replace(/-/g, '')}`;
  const chunks = [];
  for (const data of fileParts) {
    chunks.push(enc(`--${boundary}\r\nContent-Disposition: form-data; name="frame"; filename="f.jpg"\r\nContent-Type: image/jpeg\r\n\r\n`));
    chunks.push(new Uint8Array(data));
    chunks.push(enc('\r\n'));
  }
  if (meta !== null) {
    chunks.push(enc(`--${boundary}\r\nContent-Disposition: form-data; name="meta"\r\nContent-Type: application/json\r\n\r\n${JSON.stringify(meta)}\r\n`));
  }
  chunks.push(enc(`--${boundary}--\r\n`));
  let total = 0;
  for (const c of chunks) total += c.length;
  const out = new Uint8Array(total);
  let at = 0;
  for (const c of chunks) { out.set(c, at); at += c.length; }
  return { buffer: out.buffer, contentType: `multipart/form-data; boundary=${boundary}` };
}

export function metaFor(session, deviceId) {
  return {
    nonce: session.nonce,
    deviceId,
    integrityToken: 'loadtest', // accepted only where Face:LoadTestBypassIntegrity is on (staging)
    lens: 'front',
    orientation: 'portrait',
    stepTimingsMs: session.steps.map(() => 1000 + Math.floor(Math.random() * 800)), // one duration per step
    location: { lat: 26.9 + Math.random() * 0.1, lon: 75.8 + Math.random() * 0.1, accuracy: 20, mock: false },
  };
}

export function openSession(u, deviceId) {
  const res = postJson(u, '/face/sessions', { deviceId });
  sessionTime.add(res.timings.duration);
  return res;
}

export function submitFrames(u, sessionId, attempt, fileParts, meta, extraKey) {
  const m = multipart(fileParts, meta);
  const key = extraKey || `${sessionId}:${attempt}`;
  const res = http.post(`${API}/face/sessions/${sessionId}/frames`, m.buffer, {
    headers: { Authorization: `Bearer ${u.token}`, 'Content-Type': m.contentType, 'Idempotency-Key': key, 'X-App-Version': 'loadtest' },
    tags: { name: 'POST /face/sessions/:id/frames' },
    responseCallback: http.expectedStatuses({ min: 200, max: 499 }, 503),
  });
  note(res);
  submitTime.add(res.timings.duration);
  return res;
}

export function triesLeftOf(u) {
  const r = get(u, '/face/status');
  const d = body(r);
  return r.status === 200 && d ? d.triesLeft : null;
}

export function classify(res, where) {
  if (res.status >= 200 && res.status < 300) return 'ok';
  if (isBusy(res)) { (where === 'frames' ? busyAtFrames : busyBeforeCamera).add(1); return 'busy'; }
  if (res.status >= 500) return 'server';
  otherFaceErrors.add(1, { status: String(res.status), type: String(errType(res)), where });
  return 'other';
}

// Polls GET /face/checks/{id} like the app (back-off), counts the ceiling the app would hit, ends at the final deadline.
export function pollToFinal(u, checkId, startedMs) {
  const r = bars.result;
  let gap = r.poll_start_seconds;
  let ceilingNoted = false;
  for (;;) {
    sleep(gap + Math.random());
    const elapsed = (Date.now() - startedMs) / 1000;
    const res = get(u, `/face/checks/${checkId}`);
    pollTime.add(res.timings.duration);
    if (res.status === 404) { wrong404.add(1); return null; }
    const d = res.status === 200 ? body(res) : null;
    if (d && d.state && d.state !== 'Checking') {
      finalised.add(1);
      ttr.add(elapsed);
      return d.state;
    }
    if (elapsed > r.poll_ceiling_seconds && !ceilingNoted) { ceilingReached.add(1); ceilingNoted = true; }
    if (elapsed > r.final_deadline_seconds) { unfinished.add(1); return null; }
    gap = Math.min(r.poll_max_seconds, gap * 1.5);
  }
}

// One full user check. opts: { index, retryBusy, replay, poisonPct, cameraSeconds }. Returns the final user state or a marker string.
export function userFlow(u, opts) {
  const o = Object.assign({ retryBusy: 1, replay: Number(__ENV.REPLAY_PCT || 0.05), poisonPct: Number(__ENV.POISON_PCT || 0), cameraSeconds: Number(__ENV.CAMERA_S || 6) }, opts || {});
  const deviceId = `lf-dev-${u.n}-${uuid()}`;
  const triesAtStart = o.checkTries ? triesLeftOf(u) : null;
  let s = openSession(u, deviceId);
  let kind = classify(s, 'session');
  if (kind === 'busy' && o.retryBusy > 0) {
    const left = o.checkTries ? triesLeftOf(u) : null;
    if (triesAtStart !== null && left !== null && left < triesAtStart) triesConsumedOnBusy.add(1);
    sleep(Math.min(retryAfter(s), 30) + Math.random() * 5);
    s = openSession(u, deviceId);
    kind = classify(s, 'session');
  }
  if (kind !== 'ok') return kind === 'busy' ? 'busy' : 'failed';
  const session = body(s);
  sleep(o.cameraSeconds * (0.7 + Math.random() * 0.6)); // the user is in front of the camera: the API does nothing for this user now

  const poisoned = poison && Math.random() < o.poisonPct;
  const files = poisoned ? [poison].concat(frames.slice(1)) : frames;
  const key = `${session.sessionId}:1`;
  const res = submitFrames(u, session.sessionId, 1, files, metaFor(session, deviceId), key);
  const k2 = classify(res, 'frames');
  if (k2 !== 'ok') return k2 === 'busy' ? 'busy' : 'failed';
  const checkId = (body(res) || {}).checkId;
  if (!checkId) { otherFaceErrors.add(1, { status: String(res.status), type: 'no-checkId', where: 'frames' }); return 'failed'; }
  accepted.add(1);
  const startedMs = Date.now();

  if (Math.random() < o.replay) { // a lost 202 or a double tap: the SAME key must give the SAME checkId and store nothing
    const again = submitFrames(u, session.sessionId, 1, files, metaFor(session, deviceId), key);
    const d2 = body(again);
    if (again.status !== 202 || !d2 || d2.checkId !== checkId) idemMismatch.add(1);
  }
  const state = pollToFinal(u, checkId, startedMs);
  return poisoned ? `poison:${state}` : state;
}

// Background reads: the rest of the API while faces are checked.
export function backgroundBrowse(pauseSeconds) {
  const u = bgUser(__VU - 1);
  const kind = Math.random() < 0.7 ? 'plan' : 'event';
  const city = CITY_KEYS.length && Math.random() < 0.5 ? `&cityKey=${CITY_KEYS[Math.floor(Math.random() * CITY_KEYS.length)]}` : '';
  const f = get(u, `/trips/feed?kind=${kind}${city}`);
  feedTime.add(f.timings.duration);
  bgErrors.add(f.status >= 400);
  ok(f, 'feed');
  const m = get(u, '/social/me');
  bgErrors.add(m.status >= 400);
  sleep(pauseSeconds || bars.background_browse.pause_seconds);
}

export const bgScenario = {
  executor: 'constant-vus',
  exec: 'background',
  vus: bars.background_browse.vus,
  duration: __ENV.HOLD || '12m',
};
