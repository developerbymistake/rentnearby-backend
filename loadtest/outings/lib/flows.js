// Small API flows the scenarios share. Each returns the parsed data or null and never throws.
import { CITY_KEYS, data, errorType, get, overshoot, pick, planBody, post, put, uuid } from './common.js';

export function createPlan(u, visibility) {
  const res = post(u, '/trips', planBody(pick(CITY_KEYS), visibility || 'private'));
  return res.status >= 200 && res.status < 300 ? data(res) : null;
}

// Friends-visibility outing: a friend of the owner joins with one call (no request). Seed: user n and n+1 are friends.
export function friendJoin(member, tripId) {
  return post(member, `/trips/${tripId}/join-requests`, { clientRequestId: uuid(), note: null });
}

export function requestJoin(u, tripId) {
  return post(u, `/trips/${tripId}/join-requests`, { clientRequestId: uuid(), note: null });
}

export function accept(owner, requestId) {
  return post(owner, `/trips/join-requests/${requestId}/accept`);
}

export function page(u, tripId) {
  const res = get(u, `/trips/${tripId}`);
  return res.status === 200 ? data(res) : null;
}

export function sendChat(u, roomId, text) {
  return post(u, `/social/chat/rooms/${roomId}/messages`, { clientMessageId: uuid(), text });
}

export function savePlaces(owner, tripId, version, spotIds) {
  return put(owner, `/trips/${tripId}/places`, { version, places: spotIds.map((spotId) => ({ spotId })) });
}

// Counts a write that passed although the owner already stood at his limit.
export function expectLimit(res, limitTypes) {
  if (res.status >= 200 && res.status < 300) { overshoot.add(1); return false; }
  return limitTypes.indexOf(errorType(res)) >= 0;
}
