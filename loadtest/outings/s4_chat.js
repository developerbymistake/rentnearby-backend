// S4 chat: trip rooms under 100 messages per second in total, 5% of the rooms full (51 people).
// Pass: send p95 < 120 ms, no 5xx. Outbox backlog (oldest under 30 s) is read on the server (log event 7001).
// setup() builds the rooms through the API (friends-visibility outing, the seeded friend joins), so every counter
// (MemberCount, LastSeq) is written by the code under test.
import { sleep } from 'k6';
import { Trend } from 'k6/metrics';
import { baseThresholds, user } from './lib/common.js';
import { createPlan, friendJoin, page, sendChat } from './lib/flows.js';

const sendTime = new Trend('chat_send_ms', true);
const ROOMS = Number(__ENV.ROOMS || 500);

export const options = {
  setupTimeout: '30m',
  scenarios: {
    chat: { executor: 'constant-arrival-rate', rate: Number(__ENV.RATE || 100), timeUnit: '1s', duration: __ENV.HOLD || '10m', preAllocatedVUs: 400, maxVUs: 2000 },
  },
  thresholds: Object.assign({ chat_send_ms: ['p(95)<120'] }, baseThresholds),
};

export function setup() {
  const rooms = [];
  for (let i = 0; i < ROOMS; i++) {
    // Owner = an even seeded user; his friend (the next user) joins a friends-visibility plan directly.
    const ownerIndex = i * 2;
    const owner = user(ownerIndex);
    const made = createPlan(owner, 'friends');
    if (!made) continue;
    friendJoin(user(ownerIndex + 1), made.tripId);
    const p = page(owner, made.tripId);
    if (p && p.member && p.member.chatRoomId) rooms.push({ roomId: p.member.chatRoomId, a: ownerIndex, b: ownerIndex + 1 });
  }
  return { rooms };
}

export default function (ctx) {
  if (!ctx.rooms.length) { sleep(1); return; }
  const room = ctx.rooms[Math.floor(Math.random() * ctx.rooms.length)];
  const res = sendChat(user(Math.random() < 0.5 ? room.a : room.b), room.roomId, `load message ${__VU} ${__ITER}`);
  sendTime.add(res.timings.duration);
}
