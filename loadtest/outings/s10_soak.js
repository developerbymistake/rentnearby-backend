// S10 soak: the S1 mix for 4 hours.
// Pass: API memory growth under 10% between hour 1 and hour 4 (read on the host), no pool timeouts and no lock
// timeouts (log event 7204 count stays 0 in "edge.stats"), S1 thresholds hold for the whole run.
import browse, { options as s1 } from './s1_browse.js';

export const options = Object.assign({}, s1, {
  scenarios: {
    soak: {
      executor: 'ramping-vus',
      startVUs: 0,
      stages: [
        { duration: '5m', target: Number(__ENV.USERS || 20000) },
        { duration: __ENV.HOLD || '4h', target: Number(__ENV.USERS || 20000) },
        { duration: '1m', target: 0 },
      ],
    },
  },
});

export default browse;
