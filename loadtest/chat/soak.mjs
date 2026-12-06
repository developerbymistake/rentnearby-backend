// Chat soak (staging only). Real sockets, real API, real database: the parts the in-memory SocialFanoutSoakTests cannot prove.
// 200 sockets, 20 rooms x 50 members, 1 message per second per room, 10% of the sockets killed every 60 s, one API restart.
// The client applies DmMessage by seq, gap-fills with GET .../messages?afterSeq= after a DmResync, a reconnect or a seen gap.
// Pass: every member of every room ends at the room's last seq, no duplicate or out-of-order apply, p95 send-to-receive within --p95-ms.
// NOTHING here has been run by an agent. Never point it at production (it writes plans and messages for the seeded users).
import { HttpTransportType, HubConnectionBuilder, LogLevel } from '@microsoft/signalr';
import { readFileSync, writeFileSync } from 'node:fs';
import { exec } from 'node:child_process';
import { randomUUID } from 'node:crypto';

const arg = (name, def) => {
  const i = process.argv.indexOf(`--${name}`);
  return i > 0 && i + 1 < process.argv.length && !process.argv[i + 1].startsWith('--') ? process.argv[i + 1] : def;
};
const flag = (name) => process.argv.includes(`--${name}`);

const BASE = String(arg('base', process.env.BASE_URL || '')).replace(/\/$/, '');
const TOKENS = arg('tokens', process.env.TOKENS || '../outings/tokens.json');
const ROOMS_FILE = arg('rooms', '');
const SOCKETS = Number(arg('sockets', 200));
const ROOMS = Number(arg('rooms-count', 20));
const MEMBERS = Number(arg('members', 50));
const MINUTES = Number(arg('minutes', 30));
const MSG_PER_SEC = Number(arg('rate', 1));            // per room
const KILL_EVERY_S = Number(arg('kill-every', 60));
const KILL_FRACTION = Number(arg('kill-fraction', 0.1));
const RESTART_AT_MIN = Number(arg('restart-at', 15));   // minute of the one API restart; 0 = none
const RESTART_CMD = arg('restart-cmd', '');             // e.g. "docker restart rnb-api"; empty = the script asks you to do it
const SETTLE_S = Number(arg('settle', 45));
const P95_MS = Number(arg('p95-ms', 2000));
const CITY_KEY = Number(arg('city-key', 0));
const OUT = arg('out', 'soak_report.json');

if (!BASE || BASE.includes('example.invalid')) { console.error('--base (or BASE_URL) is required: the STAGING api, never production'); process.exit(2); }
if (/\/\/(www\.)?(api\.)?(bakhli|rentnearby)\.[a-z]+/i.test(BASE) && !flag('i-know-this-is-staging')) { console.error('The base url looks like production. Staging only.'); process.exit(2); }

const WS_BASE = BASE;
const API = `${BASE}/api/v1`;
const tokens = JSON.parse(readFileSync(TOKENS, 'utf8'));
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const jitter = (max) => Math.floor(Math.random() * max);

async function call(user, method, path, body) {
  const res = await fetch(`${API}${path}`, {
    method,
    headers: { Authorization: `Bearer ${user.token}`, 'Content-Type': 'application/json', 'X-App-Version': 'loadtest' },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  let json = null;
  try { json = await res.json(); } catch { /* empty body */ }
  return { status: res.status, data: json && json.data !== undefined ? json.data : json };
}

// ---------- rooms ----------
// rooms.json = [{ roomId, members: [tokenIndex, ...] }]  or  build them: public plans, everybody asks to join, the owner accepts.
async function buildRooms() {
  if (!CITY_KEY) throw new Error('--city-key (a LIVE Atlas city key of the staging catalog) is needed to build rooms');
  const rooms = [];
  const date = (d) => new Date(Date.now() + d * 864e5).toISOString().slice(0, 10);
  for (let r = 0; r < ROOMS; r++) {
    const pool = [...Array(SOCKETS).keys()];
    const picked = pool.sort(() => Math.random() - 0.5).slice(0, MEMBERS);
    const owner = tokens[picked[0]];
    const made = await call(owner, 'POST', '/trips', {
      clientTripId: randomUUID(), kind: 'plan', title: `Soak room ${r}`, about: '', seats: MEMBERS, joinGender: 'A',
      visibility: 'public', cityKey: CITY_KEY, when: { mode: 'exact', startDate: date(10), endDate: date(12) },
    });
    const tripId = made.data && (made.data.tripId || made.data.id);
    if (!tripId) { console.error(`room ${r}: create plan failed (${made.status})`); continue; }
    for (const idx of picked.slice(1)) {
      const asked = await call(tokens[idx], 'POST', `/trips/${tripId}/join-requests`, { clientRequestId: randomUUID(), note: null });
      const requestId = asked.data && (asked.data.requestId || asked.data.id || asked.data.joinRequestId);
      if (requestId) await call(owner, 'POST', `/trips/join-requests/${requestId}/accept`);
    }
    const page = await call(owner, 'GET', `/trips/${tripId}`);
    const roomId = page.data && page.data.member && page.data.member.chatRoomId;
    if (roomId) rooms.push({ roomId, members: picked });
    else console.error(`room ${r}: no chatRoomId on the plan page`);
  }
  writeFileSync('rooms.built.json', JSON.stringify(rooms));
  return rooms;
}

// ---------- clients ----------
const stats = { sent: 0, sendFailed: 0, applied: 0, duplicate: 0, gapSeen: 0, gapFillCalls: 0, gapFilled: 0, resyncs: 0, reconnects: 0, kills: 0, latencies: [] };

class Client {
  constructor(index, roomIds) {
    this.index = index;
    this.user = tokens[index];
    this.rooms = new Map(roomIds.map((id) => [id, { head: 0, pending: new Set(), seen: new Set(), known: 0, syncing: false, again: false }]));
    this.conn = null;
    this.up = false;
    this.closing = false;
  }

  async start() {
    const conn = new HubConnectionBuilder()
      .withUrl(`${WS_BASE}/hubs/chat`, { accessTokenFactory: () => this.user.token, skipNegotiation: true, transport: HttpTransportType.WebSockets })
      .configureLogging(LogLevel.None)
      .build();
    conn.on('DmMessage', (p) => this.onMessage(p));
    conn.on('DmUnread', (p) => { if (p && p.roomId && p.lastSeq) this.hint(p.roomId, p.lastSeq); });
    conn.on('DmResync', (p) => { stats.resyncs++; setTimeout(() => this.syncAll(), (p && p.retryAfterMs) || 0); });
    conn.onclose(() => { this.up = false; if (!this.closing) this.reconnect(); });
    this.conn = conn;
    await conn.start();
    this.up = true;
    await this.syncAll();
  }

  async reconnect() {
    for (let attempt = 0; !this.closing; attempt++) {
      await sleep(Math.min(30000, 500 * 2 ** attempt) + jitter(1000));
      try { stats.reconnects++; await this.start(); return; } catch { /* retry */ }
    }
  }

  async kill() {
    stats.kills++;
    try { await this.conn.stop(); } catch { /* already closed */ }
  }

  onMessage(p) {
    const room = p && this.rooms.get(p.roomId);
    const m = p && p.message;
    if (!room || !m || typeof m.seq !== 'number') return;
    this.apply(room, m);
    if (typeof m.text === 'string' && m.text.startsWith('soak|')) {
      const at = Number(m.text.split('|')[1]);
      if (at) stats.latencies.push(Date.now() - at);
    }
    if (room.pending.size > 0) { stats.gapSeen++; this.sync(p.roomId); }
  }

  hint(roomId, seq) {
    const room = this.rooms.get(roomId);
    if (!room) return;
    room.known = Math.max(room.known, seq);
    setTimeout(() => { if (room.head < room.known) this.sync(roomId); }, 3000); // the live message normally arrives first
  }

  // Apply by seq. A duplicate is a seq this client already applied; a seq the cursor jumped over (a legal hole) is not one.
  apply(room, m) {
    if (room.seen.has(m.seq)) { stats.duplicate++; return; }
    room.seen.add(m.seq);
    room.known = Math.max(room.known, m.seq);
    if (m.seq <= room.head) return;
    room.pending.add(m.seq);
    this.drain(room);
  }

  drain(room) {
    while (room.pending.delete(room.head + 1)) { room.head++; stats.applied++; }
  }

  // Seq holes are legal (before the join, expired, blocked): the cursor may move past them to firstLiveSeq - 1 and, on the last page, to lastSeq.
  raise(room, to) {
    if (!(to > room.head)) return;
    room.head = to;
    for (const s of [...room.pending]) if (s <= room.head) room.pending.delete(s);
    this.drain(room);
  }

  syncAll() { return Promise.all([...this.rooms.keys()].map((id) => this.sync(id))); }

  // A sync asked for while one is running is not dropped: it runs again right after, so a message that arrived mid-sync is never skipped.
  async sync(roomId) {
    const room = this.rooms.get(roomId);
    if (room.syncing) { room.again = true; return; }
    room.syncing = true;
    try {
      for (let round = 0; round < 5; round++) {
        room.again = false;
        await this.syncPass(roomId, room);
        if (!room.again) break;
      }
    } finally { room.syncing = false; }
  }

  async syncPass(roomId, room) {
    for (let guard = 0; guard < 50; guard++) {
      const res = await call(this.user, 'GET', `/social/chat/rooms/${roomId}/messages?afterSeq=${room.head}&limit=100`);
      if (res.status !== 200 || !res.data) return;
      const d = res.data;
      stats.gapFillCalls++;
      if (typeof d.firstLiveSeq === 'number') this.raise(room, d.firstLiveSeq - 1);
      const items = (d.items || []).slice().sort((a, b) => a.seq - b.seq);
      for (const m of items) { const before = room.head; this.apply(room, m); stats.gapFilled += room.head - before; }
      room.known = Math.max(room.known, d.lastSeq || 0);
      if (!d.hasMore || items.length === 0) {
        if (!d.hasMore && typeof d.lastSeq === 'number') this.raise(room, d.lastSeq);
        return;
      }
    }
  }
}

// ---------- run ----------
const rooms = ROOMS_FILE ? JSON.parse(readFileSync(ROOMS_FILE, 'utf8')) : await buildRooms();
if (rooms.length === 0) { console.error('no rooms'); process.exit(2); }
const roomsOf = new Map();
for (const r of rooms) for (const idx of r.members) (roomsOf.get(idx) || roomsOf.set(idx, []).get(idx)).push(r.roomId);

const clients = [];
for (const [idx, ids] of roomsOf) clients.push(new Client(idx, ids));
console.log(`rooms ${rooms.length}, sockets ${clients.length}`);
for (let i = 0; i < clients.length; i += 20) {
  await Promise.all(clients.slice(i, i + 20).map((c) => c.start().catch((e) => console.error('connect failed', c.index, String(e)))));
  await sleep(200);
}

let running = true;
const endAt = Date.now() + MINUTES * 60_000;

const senders = rooms.map(async (room) => {
  while (running && Date.now() < endAt) {
    const sender = tokens[room.members[jitter(room.members.length)]];
    const res = await call(sender, 'POST', `/social/chat/rooms/${room.roomId}/messages`, { clientMessageId: randomUUID(), text: `soak|${Date.now()}|${room.roomId}` });
    if (res.status >= 200 && res.status < 300) stats.sent++; else stats.sendFailed++;
    await sleep(Math.max(0, 1000 / MSG_PER_SEC + jitter(200) - 100));
  }
});

const killer = (async () => {
  while (running && Date.now() < endAt) {
    await sleep(KILL_EVERY_S * 1000);
    const live = clients.filter((c) => c.up);
    const n = Math.ceil(clients.length * KILL_FRACTION);
    for (const c of live.sort(() => Math.random() - 0.5).slice(0, n)) c.kill();
    console.log(`killed ${n} sockets`);
  }
})();

const restarter = (async () => {
  if (!RESTART_AT_MIN) return;
  await sleep(RESTART_AT_MIN * 60_000);
  if (!running) return;
  if (RESTART_CMD) { console.log(`restarting: ${RESTART_CMD}`); exec(RESTART_CMD, (err) => err && console.error('restart command failed', String(err))); }
  else console.log('>>> RESTART THE STAGING API NOW (the script does not stop) <<<');
})();

await Promise.all(senders);
running = false;
await Promise.all([killer.catch(() => {}), restarter.catch(() => {})]);
console.log(`traffic stopped, settling ${SETTLE_S} s`);
await sleep(SETTLE_S * 1000);
await Promise.all(clients.map((c) => c.up ? c.syncAll() : Promise.resolve()));
await sleep(3000);

// ---------- verdict ----------
const owner = (room) => tokens[room.members[0]];
const rows = [];
for (const room of rooms) {
  const res = await call(owner(room), 'GET', `/social/chat/rooms/${room.roomId}/messages?limit=1`);
  const last = res.data && res.data.lastSeq;
  const behind = room.members.filter((idx) => {
    const c = clients.find((x) => x.index === idx);
    if (!c || !c.up) return true;
    const r = c.rooms.get(room.roomId);
    return r.head < last || r.pending.size > 0; // the same cursor rule as the live client: head reaches lastSeq, nothing stays parked
  });
  rows.push({ roomId: room.roomId, lastSeq: last, membersBehind: behind.length, ok: typeof last === 'number' && behind.length === 0 });
}
const lat = stats.latencies.slice().sort((a, b) => a - b);
const p = (q) => lat.length ? lat[Math.min(lat.length - 1, Math.floor(lat.length * q))] : null;
const report = {
  minutes: MINUTES, rooms: rooms.length, sockets: clients.length, ...stats, latencies: undefined,
  latencySamples: lat.length, p50Ms: p(0.5), p95Ms: p(0.95), p99Ms: p(0.99), roomsEqual: rows.filter((r) => r.ok).length, rows,
};
writeFileSync(OUT, JSON.stringify(report, null, 2));
console.log(JSON.stringify({ ...report, rows: undefined }, null, 2));
const pass = rows.every((r) => r.ok) && (p(0.95) === null || p(0.95) <= P95_MS) && stats.sendFailed === 0;
console.log(pass ? 'PASS' : 'FAIL');
for (const c of clients) { c.closing = true; try { await c.conn.stop(); } catch { /* closed */ } }
process.exit(pass ? 0 : 1);
