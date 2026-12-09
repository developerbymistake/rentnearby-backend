// F5: Redis stopped for 2 minutes (inject/f5_redis_down.sh; window from config fault.redis_down_from_seconds / to, counted from the k6 start).
// Face routes FAIL CLOSED while Redis is down: a new session must answer 503 FaceBusy, never 200 (face_open_while_down == 0). The rest of the API keeps
// working (other_route_errors == 0: feed and /social/me still 200; feed p95 may rise, see outings S9), and after Redis is back face sessions open again
// by themselves within RECOVER_S seconds (not_recovered == 0) with no manual action. A small nominal flow runs too so accepted checks must still finish.
//   k6 run -e BASE_URL=... -e BASE_RATE=1 -e PROBE_USER_FROM=40000 loadtest/face/f5_redis_down.js
import exec from 'k6/execution';
import { Counter } from 'k6/metrics';
import { bars, tokens, iterationUser, baseThresholds, backgroundThresholds, get, isBusy, flowPool } from './lib/common.js';
import { userFlow, backgroundBrowse, openSession } from './lib/flow.js';

const rate = Number(__ENV.BASE_RATE);
if (!(rate > 0)) throw new Error('BASE_RATE (checks per second, below worker capacity) is required.');
const f = bars.fault;
const margin = Number(__ENV.MARGIN_S || 5);
const recover = Number(__ENV.RECOVER_S || 60);
const run = Number(__ENV.RUN_S || f.redis_down_to_seconds + recover + 120);
const probeFrom = Number(__ENV.PROBE_USER_FROM || Math.floor(flowPool / 2));

const openWhileDown = new Counter('face_open_while_down');
const notRecovered = new Counter('not_recovered');
const otherRouteErrors = new Counter('other_route_errors');

export const options = {
  scenarios: {
    checks: { executor: 'constant-arrival-rate', rate: Math.ceil(rate), timeUnit: '1s', duration: `${run}s`, preAllocatedVUs: 200, maxVUs: 3000, exec: 'check', gracefulStop: `${bars.result.final_deadline_seconds}s` },
    probe: { executor: 'constant-arrival-rate', rate: 4, timeUnit: '1s', duration: `${run}s`, preAllocatedVUs: 20, maxVUs: 200, exec: 'probe' },
    background: { executor: 'constant-vus', exec: 'background', vus: bars.background_browse.vus, duration: `${run + 60}s` },
  },
  // checks started inside the down window may legitimately end busy; accepted ones must still finish.
  thresholds: Object.assign(baseThresholds({ face_other_errors: [] }), { face_open_while_down: ['count==0'], not_recovered: ['count==0'], other_route_errors: [`count<=${f.other_route_errors_allowed}`] }),
};

export function check() { userFlow(iterationUser(), { retryBusy: 0 }); }

export function probe() {
  const t = exec.instance.currentTestRunDuration / 1000;
  const u = tokens[(probeFrom + exec.scenario.iterationInTest) % flowPool];
  const down = t >= f.redis_down_from_seconds + margin && t <= f.redis_down_to_seconds;
  const back = t >= f.redis_down_to_seconds + recover;
  const res = openSession(u, `lf-probe-${exec.scenario.iterationInTest}`);
  if (down && res.status === 200) openWhileDown.add(1);
  if (down && res.status !== 200 && !isBusy(res)) otherRouteErrors.add(1); // fail closed must be the designed 503, not a 500
  if (back && res.status !== 200 && res.status !== 429) notRecovered.add(1);
  const feed = get(u, '/trips/feed?kind=plan');
  if (down && feed.status >= 400) otherRouteErrors.add(1);
}

export function background() { backgroundBrowse(); }
