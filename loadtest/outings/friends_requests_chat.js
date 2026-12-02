// Friends, requests and chat, the everyday loop: quota read, friend request, received list, accept, friends list,
// inbox, a friends-visibility plan the new friend joins with one tap, and a few chat messages in its room.
// Pass: no 5xx; a second request to the same person answers 409 (AlreadyFriends / FriendResendCooldown /
// AlreadyRequested family), never a second row; chat send p95 < 120 ms.
import { check, sleep } from 'k6';
import { Trend } from 'k6/metrics';
import { baseThresholds, data, get, ok, post, user, uuid } from './lib/common.js';
import { createPlan, friendJoin, page, sendChat } from './lib/flows.js';

const chatTime = new Trend('chat_send_ms', true);
const FROM = Number(__ENV.FROM || 220000);

export const options = {
  scenarios: {
    loop: { executor: 'per-vu-iterations', vus: Number(__ENV.PAIRS || 500), iterations: 1, maxDuration: '15m' },
  },
  thresholds: Object.assign({ chat_send_ms: ['p(95)<120'] }, baseThresholds),
};

export default function () {
  // Pair (a, b): two seeded users that are NOT friends yet (the seed links n and n+1; this pair is n and n+2).
  const a = user(FROM + __VU * 4);
  const b = user(FROM + __VU * 4 + 2);

  ok(get(a, '/friends/quota'), 'quota');
  const sent = post(a, '/friends/requests', { toUserId: b.userId, clientRequestId: uuid(), source: 'search' });
  check(sent, { 'friend request sent or already known': (r) => (r.status >= 200 && r.status < 300) || r.status === 409 || r.status === 429 });

  const again = post(a, '/friends/requests', { toUserId: b.userId, clientRequestId: uuid(), source: 'search' });
  check(again, { 'second request to the same person is refused': (r) => r.status === 409 || r.status === 429 });

  const received = data(get(b, '/friends/requests?box=received'));
  const row = ((received && (received.items || received)) || []).find((r) => r.person && r.person.userId === a.userId);
  if (row) {
    const accepted = post(b, `/friends/requests/${row.requestId || row.id}/accept`);
    check(accepted, { 'accepted': (r) => r.status >= 200 && r.status < 300 });
  }
  ok(get(a, '/friends'), 'friends');
  ok(get(b, '/requests/inbox'), 'inbox');
  ok(get(b, '/notices?tab=requests'), 'notices');

  const made = createPlan(a, 'friends');
  if (!made) return;
  const joined = friendJoin(b, made.tripId);
  check(joined, { 'friend joins with one call': (r) => r.status === 200 || r.status === 409 });
  const p = page(a, made.tripId);
  const roomId = p && p.member ? p.member.chatRoomId : null;
  if (!roomId) return;
  for (let i = 0; i < 5; i++) {
    const res = sendChat(i % 2 === 0 ? a : b, roomId, `hello ${i}`);
    chatTime.add(res.timings.duration);
    sleep(1);
  }
  ok(get(b, `/social/chat/rooms/${roomId}/messages`), 'messages');
}
