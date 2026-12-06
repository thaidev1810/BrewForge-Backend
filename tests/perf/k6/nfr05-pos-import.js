// NFR-05 (Review 2): the import of a 20,000-line POS file takes at most 10 s.
//
//   k6 run -e BASE_URL=https://staging.example -e SEED_PASSWORD=... tests/perf/k6/nfr05-pos-import.js
//
// Builds a CSV of 20,000 lines in the layout of samples/pos-import-sample.csv
// (branch_code, drink_code, trading_date, quantity) with distinct branch, drink and day, signs in as the branch
// manager and uploads it once. Rows the server refuses (drink not live at the branch that day, branch out of scope)
// still go through the whole import, so the timing covers all 20,000 lines; the result prints accepted and rejected.
// It WRITES sales records: run it on staging or a local database, never on the shared demo server.
import http from 'k6/http';
import { check } from 'k6';

const BASE_URL = (__ENV.BASE_URL || 'http://localhost:5113').replace(/\/$/, '');
const PASSWORD = __ENV.SEED_PASSWORD || 'BrewForge@2026';
const USER = __ENV.USER_NAME || 'branchmgr';
const BRANCH = __ENV.BRANCH || 'B01';
const LINES = Number(__ENV.LINES || 20000);
const DRINKS = (__ENV.DRINKS || 'R01,R02,R03,R04,R05,R06,R07,R08,R10').split(',');

export const options = {
  scenarios: { import_once: { executor: 'shared-iterations', vus: 1, iterations: 1, maxDuration: '2m' } },
  thresholds: {
    'http_req_duration{kind:import}': ['max<10000'],
    checks: ['rate==1'],
  },
};

function buildCsv() {
  const rows = ['branch_code,drink_code,trading_date,quantity'];
  // one line per (drink, day) going back from yesterday, so no line repeats a branch, drink and day
  const day = new Date();
  day.setUTCHours(0, 0, 0, 0);
  for (let i = 0; rows.length <= LINES; i++) {
    const drink = DRINKS[i % DRINKS.length];
    const back = Math.floor(i / DRINKS.length) + 1;
    const d = new Date(day.getTime() - back * 86400000).toISOString().slice(0, 10);
    rows.push(`${BRANCH},${drink},${d},${50 + (i % 150)}`);
  }
  return rows.join('\n') + '\n';
}

const CSV = buildCsv();

export function setup() {
  const res = http.post(`${BASE_URL}/api/v1/auth/login`, JSON.stringify({ username: USER, password: PASSWORD }), {
    headers: { 'Content-Type': 'application/json' },
  });
  if (res.status !== 200) throw new Error(`login ${USER} failed: ${res.status} ${res.body}`);
  return { token: res.json('accessToken') };
}

export default function (data) {
  const body = { file: http.file(CSV, `nfr05-${LINES}-lines.csv`, 'text/csv') };
  const res = http.post(`${BASE_URL}/api/v1/sales/import`, body, {
    headers: { Authorization: `Bearer ${data.token}`, 'Idempotency-Key': `nfr05-${Date.now()}` },
    tags: { kind: 'import' },
    timeout: '60s',
  });
  check(res, { 'import answered 200': (r) => r.status === 200 });
  if (res.status === 200) {
    const r = res.json();
    console.log(`lines=${LINES} time=${res.timings.duration.toFixed(0)} ms accepted=${r.accepted} rejected=${r.rejected}`);
  } else {
    console.log(`status=${res.status} body=${res.body}`);
  }
}
