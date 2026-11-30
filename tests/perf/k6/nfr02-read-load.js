// NFR-02 (Review 2): p95 of the read endpoints <= 500 ms with 50 concurrent users for 5 minutes, on seeded data.
//
//   k6 run -e BASE_URL=https://staging.example -e SEED_PASSWORD=... tests/perf/k6/nfr02-read-load.js
//
// Signs in once per role in setup() (Argon2id makes sign-in deliberately slow, so it is not part of the load),
// then every virtual user loops over the read screens of a role. The run fails when a threshold is missed.
import http from 'k6/http';
import { check, sleep } from 'k6';

const BASE_URL = (__ENV.BASE_URL || 'http://localhost:5113').replace(/\/$/, '');
const PASSWORD = __ENV.SEED_PASSWORD || 'BrewForge@2026';
const VUS = Number(__ENV.VUS || 50);
const DURATION = __ENV.DURATION || '5m';

export const options = {
  scenarios: {
    read_endpoints: { executor: 'constant-vus', vus: VUS, duration: DURATION },
  },
  thresholds: {
    'http_req_duration{kind:read}': ['p(95)<500'],
    'http_req_failed{kind:read}': ['rate<0.01'],
    checks: ['rate>0.99'],
  },
  summaryTrendStats: ['avg', 'min', 'med', 'p(90)', 'p(95)', 'p(99)', 'max'],
};

// The read screens of each role (GET only, nothing is changed).
const ROLES = {
  branchmgr: [
    '/api/v1/sales?page=1&size=20',
    '/api/v1/sales/drinks',
    '/api/v1/dashboards/training-progress',
    '/api/v1/me/notifications/unread-count',
    '/api/v1/branches',
  ],
  rdmanager: [
    '/api/v1/recipes?page=1&size=20',
    '/api/v1/sales?page=1&size=20',
    '/api/v1/courses',
    '/api/v1/dashboards/branch-performance',
    '/api/v1/products',
  ],
  trainer: [
    '/api/v1/courses',
    '/api/v1/me/notifications',
    '/api/v1/dashboards/training-progress',
  ],
  trainee: [
    '/api/v1/auth/me',
    '/api/v1/me/notifications',
    '/api/v1/me/notifications/unread-count',
  ],
};

export function setup() {
  const tokens = {};
  for (const username of Object.keys(ROLES)) {
    const res = http.post(`${BASE_URL}/api/v1/auth/login`, JSON.stringify({ username, password: PASSWORD }), {
      headers: { 'Content-Type': 'application/json' },
      tags: { kind: 'login' },
    });
    if (res.status !== 200) {
      throw new Error(`login ${username} failed: ${res.status} ${res.body}`);
    }
    tokens[username] = res.json('accessToken');
  }
  return tokens;
}

export default function (tokens) {
  const users = Object.keys(ROLES);
  const user = users[(__VU - 1) % users.length];
  const params = { headers: { Authorization: `Bearer ${tokens[user]}` }, tags: { kind: 'read' } };
  for (const path of ROLES[user]) {
    const res = http.get(`${BASE_URL}${path}`, Object.assign({}, params, { tags: { kind: 'read', name: path.split('?')[0] } }));
    check(res, { [`${path.split('?')[0]} is 200`]: (r) => r.status === 200 });
    sleep(Math.random() * 0.5);
  }
  sleep(1);
}
