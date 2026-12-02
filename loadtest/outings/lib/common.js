// Shared helpers of the outing load scripts (k6). Nothing here is run by an agent; see README.md.
import http from 'k6/http';
import { check } from 'k6';
import { SharedArray } from 'k6/data';
import { Counter, Trend } from 'k6/metrics';

export const BASE = (__ENV.BASE_URL || 'https://staging.example.invalid').replace(/\/$/, '');
export const API = `${BASE}/api/v1`;
export const WS = BASE.replace(/^http/, 'ws');

// tokens.json = [{ n, userId, token }] written by tools/MintTokens.
export const tokens = new SharedArray('tokens', () => JSON.parse(open(__ENV.TOKENS || '../tokens.json')));

export const CITY_KEYS = (__ENV.CITY_KEYS || '').split(',').filter((x) => x).map(Number);

export const refused = new Counter('refused_by_rule');     // 409 / 422 / 429 answered as designed
export const serverErrors = new Counter('server_errors');  // any 5xx
export const overshoot = new Counter('limit_overshoot');   // a write that passed above its limit
export const feedTime = new Trend('feed_ms', true);
export const pageTime = new Trend('page_ms', true);
export const writeTime = new Trend('write_ms', true);

export function user(index) {
  return tokens[index % tokens.length];
}

export function vuUser() {
  return user(__VU - 1);
}

export function headers(u, extra) {
  return Object.assign({ Authorization: `Bearer ${u.token}`, 'Content-Type': 'application/json', 'X-App-Version': 'loadtest' }, extra || {});
}

export function get(u, path, etag) {
  const res = http.get(`${API}${path}`, { headers: headers(u, etag ? { 'If-None-Match': etag } : null), tags: { name: tagOf(path) } });
  note(res);
  return res;
}

export function send(method, u, path, body) {
  const res = http.request(method, `${API}${path}`, body === undefined ? null : JSON.stringify(body), { headers: headers(u), tags: { name: `${method} ${tagOf(path)}` } });
  note(res);
  writeTime.add(res.timings.duration);
  return res;
}

export function post(u, path, body) { return send('POST', u, path, body); }
export function put(u, path, body) { return send('PUT', u, path, body); }
export function del(u, path) { return send('DELETE', u, path); }

// Replaces ids in a path so k6 groups requests by route, not by id.
export function tagOf(path) {
  return path.split('?')[0].replace(/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/gi, ':id').replace(/\/\d+(?=\/|$)/g, '/:n');
}

function note(res) {
  if (res.status >= 500) serverErrors.add(1);
  else if (res.status === 409 || res.status === 422 || res.status === 429) refused.add(1);
}

export function data(res) {
  try { return res.json('data'); } catch (_) { return null; }
}

export function errorType(res) {
  try { return res.json('error.type'); } catch (_) { return null; }
}

export function ok(res, name) {
  return check(res, { [name || 'status 2xx or 304']: (r) => (r.status >= 200 && r.status < 300) || r.status === 304 });
}

export function uuid() {
  return 'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, (c) => {
    const r = (Math.random() * 16) | 0;
    return (c === 'x' ? r : (r & 0x3) | 0x8).toString(16);
  });
}

export function pick(list) {
  return list[Math.floor(Math.random() * list.length)];
}

export function istDate(daysAhead) {
  const d = new Date(Date.now() + 5.5 * 3600 * 1000 + daysAhead * 86400 * 1000);
  return d.toISOString().slice(0, 10);
}

export function planBody(cityKey, visibility) {
  return {
    clientTripId: uuid(), kind: 'plan', title: `Load plan ${__VU} ${__ITER}`, about: '', seats: 6, joinGender: 'A',
    visibility: visibility || 'private', cityKey, when: { mode: 'exact', startDate: istDate(10), endDate: istDate(12) },
  };
}

// The thresholds every script shares: no 5xx, no limit overshoot.
export const baseThresholds = {
  server_errors: ['count==0'],
  limit_overshoot: ['count==0'],
};
