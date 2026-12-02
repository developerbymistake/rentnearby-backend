// Taxi and stay on dates (07 section 3): travel details write the plan dates, then the taxi sheet and the stay search
// read them. Needs the Trip bookings switch ON on staging and at least one approved stay and taxi in the seeded cities.
// Pass: no 5xx; a rough-date plan answers 409 TripDatesRequired for a taxi request; an exact-date plan gets its pickup
// places; the dates outside the plan answer 400 StayDatesOutsideTrip.
import { check, sleep } from 'k6';
import { baseThresholds, CITY_KEYS, data, errorType, get, istDate, pick, post, put, user, uuid } from './lib/common.js';
import { createPlan } from './lib/flows.js';

const FROM = Number(__ENV.FROM || 210000);

export const options = {
  scenarios: {
    dates: { executor: 'per-vu-iterations', vus: Number(__ENV.USERS || 300), iterations: 1, maxDuration: '15m' },
  },
  thresholds: baseThresholds,
};

export default function () {
  const u = user(FROM + __VU);
  const cityKey = pick(CITY_KEYS);

  // Rough plan: no dates yet, so a taxi request must ask for them.
  const rough = post(u, '/trips', {
    clientTripId: uuid(), kind: 'plan', title: `Load rough ${__VU}`, about: '', seats: 4, joinGender: 'A', visibility: 'private',
    cityKey, when: { mode: 'rough', months: 2 },
  });
  const roughTrip = data(rough);
  if (roughTrip && roughTrip.tripId) {
    const taxi = post(u, `/trips/${roughTrip.tripId}/taxi-request`, taxiBody(cityKey, [istDate(12)]));
    check(taxi, { 'rough plan: taxi asks for dates': (r) => r.status === 409 && errorType(r) === 'TripDatesRequired' });

    // The ONLY writer of plan dates after create.
    const page = data(get(u, `/trips/${roughTrip.tripId}`));
    const travel = put(u, `/trips/${roughTrip.tripId}/travel`, {
      when: { mode: 'exact', startDate: istDate(12), endDate: istDate(14) }, adults: 2, children: 0, version: page ? page.version : 1,
    });
    check(travel, { 'travel details saved': (r) => r.status === 200 });
  }

  const exact = createPlan(u, 'private');
  if (!exact) return;
  sleep(1);
  const pickup = get(u, `/trips/${exact.tripId}/taxi-request/pickup-places`);
  check(pickup, { 'pickup places answer': (r) => r.status === 200 });

  const similar = get(u, `/trips/${exact.tripId}/steps/stay/similar-stays`);
  check(similar, { 'stay search answers': (r) => r.status === 200 || r.status === 403 });
  const stays = data(similar);
  const first = stays && (stays.items || stays)[0];
  if (first) {
    const outside = post(u, `/trips/${exact.tripId}/enquiries`, {
      kind: 'Stay', listingIds: [first.listingId || first.id], checkIn: istDate(40), checkOut: istDate(42), sharePhone: false,
      clientRequestId: uuid(), stepKey: 'stay',
    });
    check(outside, { 'stay dates outside the plan are refused': (r) => r.status === 400 && errorType(r) === 'StayDatesOutsideTrip' });
  }
}

function taxiBody(cityKey, dates) {
  return {
    clientRequestId: uuid(), pickup: { on: true, cityKey }, sightseeing: { on: true, dates },
    drop: { on: true, sameAsPickup: true, cityKey: null }, seats: 4, sharePlaces: true,
  };
}
