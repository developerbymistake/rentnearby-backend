// F6: the admin review list with 10,000 AwaitingAdmin rows (seed/seed_review_rows.sql), keyset paging through the whole list, plus detail reads.
// Admin token: tools/MintTokens --admin (admin_token.json). Pass (config admin_list): list p95 < 200 ms, detail p95 < 400 ms, and EXPLAIN shows
// ix_facechecks_review and no full scan (seed/explain_f6.sql, run by the operator). Route: GET /api/v1/admin/face-checks?limit=&cursor=, then
// GET /api/v1/admin/face-checks/{id} (RentNearBy.Api/Endpoints/AdminFaceReviewEndpoints.cs). No image URL is in a list row (FaceAdminDtos.cs).
//   k6 run -e BASE_URL=... -e ADMIN_TOKEN=./admin_token.json f6_admin_list.js   (ADMIN_TOKEN is relative to this script)
import http from 'k6/http';
import { check, sleep } from 'k6';
import { Trend, Counter } from 'k6/metrics';
import { bars, API } from './lib/common.js';

const admin = JSON.parse(open(__ENV.ADMIN_TOKEN || './admin_token.json'))[0];
const cfg = bars.admin_list;
const listTime = new Trend('admin_list_ms', true);
const detailTime = new Trend('admin_detail_ms', true);
const errors = new Counter('admin_errors');
const pages = new Counter('admin_pages');
const seen = new Counter('admin_rows_seen');

export const options = {
  scenarios: { admins: { executor: 'constant-vus', vus: Number(__ENV.ADMINS || 5), duration: __ENV.HOLD || '5m' } },
  thresholds: {
    admin_list_ms: [`p(95)<${cfg.list_p95_ms}`],
    admin_detail_ms: [`p(95)<${cfg.detail_p95_ms}`],
    admin_errors: ['count==0'],
  },
};

const h = { Authorization: `Bearer ${admin.token}`, 'X-App-Version': 'loadtest' };

export default function () {
  let cursor = null;
  let first = null;
  for (let page = 0; page < Math.ceil(cfg.rows / cfg.page_size) + 2; page++) {
    const q = `limit=${cfg.page_size}${cursor ? `&cursor=${encodeURIComponent(cursor)}` : ''}`;
    const res = http.get(`${API}/admin/face-checks?${q}`, { headers: h, tags: { name: 'GET /admin/face-checks' } });
    listTime.add(res.timings.duration);
    if (res.status !== 200) { errors.add(1); return; }
    const d = res.json('data');
    pages.add(1);
    seen.add(d.items.length);
    if (!first && d.items.length) first = d.items[Math.floor(Math.random() * d.items.length)].id;
    if (page % 25 === 0 && first) {
      const det = http.get(`${API}/admin/face-checks/${first}`, { headers: h, tags: { name: 'GET /admin/face-checks/:id' } });
      detailTime.add(det.timings.duration);
      check(det, { 'detail 200': (r) => r.status === 200 }) || errors.add(1);
      first = null;
    }
    if (!d.hasMore || !d.nextCursor) break;
    cursor = d.nextCursor;
    sleep(0.05);
  }
}
