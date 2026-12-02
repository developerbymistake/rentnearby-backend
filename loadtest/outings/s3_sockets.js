// S3 sockets: 20,000 WebSockets (ONE per user), idle with keep-alive for 20 min.
// Pass: no drops, API memory under 10 GB (read on the host). A miss opens work order S-OUT.
import { vuUser } from './lib/common.js';
import { hub } from './lib/signalr.js';

const HOLD = Number(__ENV.HOLD_SECONDS || 1200);

export const options = {
  scenarios: {
    sockets: {
      executor: 'ramping-vus',
      startVUs: 0,
      stages: [
        { duration: __ENV.RAMP || '2m', target: Number(__ENV.USERS || 20000) },
        { duration: `${HOLD}s`, target: Number(__ENV.USERS || 20000) },
      ],
      gracefulStop: '30s',
    },
  },
  thresholds: {
    hub_dropped: ['count==0'],
    hub_connect_ms: ['p(95)<2000'],
  },
};

export default function () {
  hub(vuUser(), HOLD, (api) => api.invoke('JoinDistrict', [__ENV.DISTRICT_ID || '00000000-0000-0000-0000-000000000000']));
}
