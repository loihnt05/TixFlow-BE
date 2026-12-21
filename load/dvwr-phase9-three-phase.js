import http from 'k6/http';
import { check, fail, sleep } from 'k6';
import exec from 'k6/execution';
import { SharedArray } from 'k6/data';
import { Counter, Rate, Trend } from 'k6/metrics';

// DVWR-P9 3-Phase Dynamic Traffic Regime Benchmark:
//   Phase 1 (0s..35s):   Low Traffic (~2 joins/s) — measures low-traffic wait friction & AI Fast-Path bypass
//   Phase 2 (35s..55s):  Flash Surge (600 concurrent burst joins, 120 buyers competing for 50 real tickets)
//   Phase 3 (60s..105s): Post-Surge Low Recovery (~1.5 joins/s) — measures hysteresis recovery & fast-path return
const customers = new SharedArray('phase09-customers', () => JSON.parse(open('/state/tokens.json')).customers);
const base = __ENV.BASE_URL || 'http://nginx:8080';
const runId = __ENV.RUN_ID || 'dvwr-3phase';
const session = '80000000-0000-0000-0000-000000000002';
const ticketType = '80000000-0000-0000-0000-000000000003';

const p1Joins = new Counter('p1_low_joins');
const p1FastPath = new Counter('p1_low_fastpath');
const p1WaitMs = new Trend('p1_low_wait_ms', true);

const p2Joins = new Counter('p2_surge_joins');
const p2Admitted = new Counter('p2_surge_admitted');
const p2Holds = new Counter('p2_surge_holds');
const p2Conflicts = new Counter('p2_surge_conflicts');
const p2HoldMs = new Trend('p2_surge_hold_ms', true);
const p2DecisionMs = new Trend('p2_surge_decision_ms', true);
const p2HighSurgeRegime = new Counter('p2_regime_high_surge');

const p3Joins = new Counter('p3_recovery_joins');
const p3FastPath = new Counter('p3_recovery_fastpath');
const p3WaitMs = new Trend('p3_recovery_wait_ms', true);
const p3LowRegime = new Counter('p3_regime_low');

const technical = new Rate('dvwr3p_technical_errors');

export const options = {
  scenarios: {
    phase1_low: {
      executor: 'constant-arrival-rate',
      exec: 'phase1Low',
      rate: 2,
      timeUnit: '1s',
      duration: '35s',
      preAllocatedVUs: 10,
      maxVUs: 30,
      startTime: '0s',
      gracefulStop: '30s',
    },
    phase2_surge: {
      executor: 'per-vu-iterations',
      exec: 'phase2Surge',
      vus: 30,
      iterations: 1,
      startTime: '36s',
      maxDuration: '3m',
      gracefulStop: '30s',
    },
    phase3_recovery: {
      executor: 'constant-arrival-rate',
      exec: 'phase3Recovery',
      rate: 2,
      timeUnit: '1s',
      duration: '40s',
      preAllocatedVUs: 10,
      maxVUs: 30,
      startTime: '68s',
      gracefulStop: '30s',
    },
  },
  setupTimeout: '120s',
  batch: 20,
  batchPerHost: 20,
  summaryTrendStats: ['avg', 'min', 'med', 'max', 'p(95)', 'p(99)'],
  thresholds: {
    dvwr3p_technical_errors: ['rate==0'],
  },
  systemTags: ['status', 'method', 'name', 'scenario', 'expected_response', 'check'],
};

http.setResponseCallback(http.expectedStatuses(200, 201, 204, 409));

function body(response) {
  try {
    return response.json();
  } catch (_) {
    return {};
  }
}

function params(token, name, key, admissionToken, ticket) {
  const headers = {
    Authorization: `Bearer ${token}`,
    'Content-Type': 'application/json',
  };
  if (key) headers['Idempotency-Key'] = key;
  if (admissionToken) headers['X-Admission-Token'] = admissionToken;
  if (ticket) headers['X-Waiting-Room-Ticket'] = ticket;
  return { timeout: '30s', tags: { name }, headers };
}

function assertStatus(response, name, expected) {
  const ok = expected.includes(response.status);
  technical.add(!ok, { endpoint: name });
  check(response, { [`${name} ok`]: () => ok });
  return body(response);
}

export function setup() {
  for (let i = 0; i < 60; i++) {
    if (http.get(`${base}/health`, { tags: { name: 'setup-health' } }).status === 200) {
      const me = http.get(`${base}/api/v1/users/me`, params(customers[0], 'setup-user'));
      if (me.status !== 200) fail(`Load identity unavailable: ${me.status}`);
      return;
    }
    sleep(1);
  }
  fail('API health unavailable');
}

function waitUntilAdmitted(token, joinData, startedMs, phaseTag) {
  if (joinData.mode === 'Direct') {
    return { waitMs: Date.now() - startedMs, admissionToken: joinData.admissionToken || null, fastPath: Boolean(joinData.fastPathGranted) };
  }

  let ticket = joinData.ticket || null;
  const queueId = joinData.queueId;
  for (let poll = 0; poll < 60; poll++) {
    sleep(1.5 + Math.random() * 0.5);
    const resp = http.get(
      `${base}/api/v1/waiting-room/status?queueId=${queueId}`,
      params(token, `${phaseTag}_status`, null, null, ticket),
    );
    const parsed = assertStatus(resp, `${phaseTag}_status`, [200]);
    if (resp.status !== 200) return { waitMs: Date.now() - startedMs, admissionToken: null, fastPath: false };
    const st = parsed.data || {};
    if (st.ticket) ticket = st.ticket;
    if (st.trafficRegime === 'HighSurge') p2HighSurgeRegime.add(1);
    if (st.trafficRegime === 'Low') p3LowRegime.add(1);
    if (st.status === 'Admitted' && st.admissionToken) {
      return { waitMs: Date.now() - startedMs, admissionToken: st.admissionToken, fastPath: false };
    }
  }
  technical.add(true, { endpoint: `${phaseTag}_timeout` });
  return { waitMs: Date.now() - startedMs, admissionToken: null, fastPath: false };
}

export function phase1Low() {
  const idx = 100 + exec.scenario.iterationInTest;
  const token = customers[idx % customers.length];
  const t0 = Date.now();
  const resp = http.post(
    `${base}/api/v1/waiting-room/join`,
    JSON.stringify({ eventSessionId: session }),
    params(token, 'p1_join'),
  );
  const parsed = assertStatus(resp, 'p1_join', [200]);
  if (resp.status !== 200) return;
  const data = parsed.data || {};
  p1Joins.add(1);
  const res = waitUntilAdmitted(token, data, t0, 'p1');
  if (res.fastPath) p1FastPath.add(1);
  // Record wait time after initial 18s warm-up hysteresis so AI Low-traffic fast-path effect is cleanly measured
  if (exec.scenario.iterationInTest >= 30) {
    p1WaitMs.add(res.waitMs);
  }
}

export function phase2Surge() {
  const group = exec.vu.idInTest - 1;
  const baseIdx = 1000 + group * 20;
  const t0 = Date.now();

  const requests = Array.from({ length: 20 }, (_, local) => [
    'POST',
    `${base}/api/v1/waiting-room/join`,
    JSON.stringify({ eventSessionId: session }),
    params(customers[baseIdx + local], 'p2_join'),
  ]);
  const responses = http.batch(requests);
  const buyers = [];
  const abandonList = [];

  for (let local = 0; local < 20; local++) {
    const resp = responses[local];
    const parsed = assertStatus(resp, 'p2_join', [200]);
    if (resp.status !== 200) continue;
    const data = parsed.data || {};
    p2Joins.add(1);
    if (data.trafficRegime === 'HighSurge') p2HighSurgeRegime.add(1);
    const c = {
      idx: baseIdx + local,
      token: customers[baseIdx + local],
      queueId: data.queueId,
      ticket: data.ticket || null,
      admissionToken: data.admissionToken || null,
      direct: data.mode === 'Direct',
      started: t0,
    };
    if (local < 4) buyers.push(c);
    else if (!c.direct && c.queueId) abandonList.push(c);
  }

  if (abandonList.length > 0) {
    http.batch(
      abandonList.map((c) => [
        'DELETE',
        `${base}/api/v1/waiting-room/${c.queueId}`,
        null,
        params(c.token, 'p2_abandon', null, null, c.ticket),
      ]),
    );
  }

  for (const c of buyers) {
    const res = c.direct
      ? { waitMs: Date.now() - c.started, admissionToken: c.admissionToken }
      : waitUntilAdmitted(c.token, { mode: 'Waiting', queueId: c.queueId, ticket: c.ticket }, c.started, 'p2');
    p2Admitted.add(1);
    p2DecisionMs.add(res.waitMs);

    const payload = JSON.stringify({
      eventSessionId: session,
      items: [{ ticketTypeId: ticketType, inventoryMode: 'GeneralAdmission', quantity: 1 }],
    });
    const holdResp = http.post(
      `${base}/api/v1/holds`,
      payload,
      params(c.token, 'p2_hold', `${runId}-p2-hold-${c.idx}`, res.admissionToken, null),
    );
    p2HoldMs.add(holdResp.timings.duration);
    const holdBody = assertStatus(holdResp, 'p2_hold', [201, 409]);
    if (holdResp.status === 201) p2Holds.add(1);
    else if (holdResp.status === 409 && holdBody.code === 'INSUFFICIENT_CAPACITY') p2Conflicts.add(1);
    else technical.add(true, { endpoint: 'p2_hold_code' });
  }
}

export function phase3Recovery() {
  const idx = 5000 + exec.scenario.iterationInTest;
  const token = customers[idx % customers.length];
  const t0 = Date.now();
  const resp = http.post(
    `${base}/api/v1/waiting-room/join`,
    JSON.stringify({ eventSessionId: session }),
    params(token, 'p3_join'),
  );
  const parsed = assertStatus(resp, 'p3_join', [200]);
  if (resp.status !== 200) return;
  const data = parsed.data || {};
  p3Joins.add(1);
  if (data.trafficRegime === 'Low') p3LowRegime.add(1);
  const res = waitUntilAdmitted(token, data, t0, 'p3');
  if (res.fastPath) p3FastPath.add(1);
  if (exec.scenario.iterationInTest >= 30) {
    p3WaitMs.add(res.waitMs);
  }
}

export function handleSummary(data) {
  return { '/reports/summary.json': JSON.stringify(data, null, 2) };
}
