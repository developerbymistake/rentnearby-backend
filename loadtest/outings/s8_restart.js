// S8 restart: run together with s1_browse.js; the operator kills and restarts the API container at minute 3.
// Every socket drops at once; each client waits a random 2-30 s before its first retry (the app rule), then
// 5 / 10 / 20 / 30 s each x (0.5-1.5).
// Pass: connect rate under 1,500 per second (read "hub_connected" rate in the k6 summary and the proxy log), and the
// API back under the S1 thresholds within 90 s of the restart. A miss opens work order S-OUT.
import { sleep } from 'k6';
import { vuUser } from './lib/common.js';
import { hub } from './lib/signalr.js';

export const options = {
  scenarios: {
    sockets: { executor: 'constant-vus', vus: Number(__ENV.USERS || 20000), duration: __ENV.HOLD || '10m', gracefulStop: '30s' },
  },
  thresholds: {
    hub_connect_ms: ['p(95)<3000'],
  },
};

const RETRY = [5, 10, 20, 30];

export default function () {
  let attempt = 0;
  // The first connect of the run is spread like a reconnect after a restart.
  if (__ITER === 0) sleep(2 + Math.random() * 28);
  for (;;) {
    const started = Date.now();
    hub(vuUser(), 3600);
    if (Date.now() - started > 60000) attempt = 0;
    const wait = attempt === 0 ? 2 + Math.random() * 28 : RETRY[Math.min(attempt - 1, RETRY.length - 1)] * (0.5 + Math.random());
    attempt++;
    sleep(wait);
    if (attempt > 20) return;
  }
}
