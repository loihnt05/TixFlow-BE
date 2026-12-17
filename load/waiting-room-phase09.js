import http from 'k6/http';
import { check, fail, sleep } from 'k6';
import exec from 'k6/execution';
import { SharedArray } from 'k6/data';
import { Counter, Rate, Trend } from 'k6/metrics';

// One VU joins 20 distinct customers concurrently, then follows four through
// admission and Hold. This bounds k6 memory without reducing the join burst.
const customers = new SharedArray('phase09-customers', () => JSON.parse(open('/state/tokens.json')).customers);
const base = __ENV.BASE_URL || 'http://nginx:8080';
const mode = __ENV.WAITING_ROOM_MODE || 'Active';
const arrivals = Number(__ENV.WAITING_ROOM_ARRIVALS || 5000);
const runId = __ENV.RUN_ID || 'phase09';
const groupSize = 20;
const followedPerGroup = 4;
const groups = arrivals / groupSize;
const session = '80000000-0000-0000-0000-000000000002';
const ticketType = '80000000-0000-0000-0000-000000000003';
if (!['Active', 'Disabled'].includes(mode) || !Number.isInteger(arrivals)
    || arrivals < 20 || arrivals > 5000 || !Number.isInteger(groups))
  throw new Error('Phase 09 arrivals must be a multiple of 20 in [20, 5000]');

const joins = new Counter('wr09_joins');
const admitted = new Counter('wr09_admitted');
const abandoned = new Counter('wr09_abandoned');
const holds = new Counter('wr09_holds');
const conflicts = new Counter('wr09_capacity_conflicts');
const technical = new Rate('wr09_technical_errors');
const joinLatency = new Trend('wr09_join_latency_ms', true);
const statusLatency = new Trend('wr09_status_latency_ms', true);
const holdLatency = new Trend('wr09_hold_latency_ms', true);
const decisionTime = new Trend('wr09_join_to_decision_ms', true);

export const options = {
  scenarios: { burst: { executor: 'per-vu-iterations', exec: 'burst', vus: groups,
    iterations: 1, maxDuration: '12m', gracefulStop: '30s' } },
  setupTimeout: '120s',
  batch: 20, batchPerHost: 20,
  summaryTrendStats: ['avg', 'min', 'med', 'max', 'p(95)', 'p(99)'],
  thresholds: { checks: ['rate==1'], wr09_technical_errors: ['rate==0'],
    dropped_iterations: ['count==0'] },
  systemTags: ['status', 'method', 'name', 'scenario', 'expected_response', 'check'],
};
http.setResponseCallback(http.expectedStatuses(200, 201, 204, 409));

function body(response) { try { return response.json(); } catch (_) { return {}; } }
function params(token, name, key, admissionToken) {
  return { timeout: '30s', tags: { name }, headers: {
    Authorization: `Bearer ${token}`, 'Content-Type': 'application/json',
    ...(key ? { 'Idempotency-Key': key } : {}),
    ...(admissionToken ? { 'X-Admission-Token': admissionToken } : {}),
  } };
}
function assertResponse(response, name, expected) {
  const ok = expected.includes(response.status);
  technical.add(!ok, { endpoint: name });
  check(response, { [`${name} expected status`]: () => ok });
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

function attemptHold(customer) {
  const payload = JSON.stringify({ eventSessionId: session,
    items: [{ ticketTypeId: ticketType, inventoryMode: 'GeneralAdmission', quantity: 1 }] });
  const response = http.post(`${base}/api/v1/holds`, payload,
    params(customer.token, 'wr09_hold', `${runId}-hold-${customer.index}`, customer.admissionToken));
  holdLatency.add(response.timings.duration);
  const result = assertResponse(response, 'wr09_hold', [201, 409]);
  if (response.status === 201) { holds.add(1); return; }
  if (response.status === 409 && result.code === 'INSUFFICIENT_CAPACITY') { conflicts.add(1); return; }
  technical.add(true, { endpoint: 'wr09_hold_code' });
  check(response, { 'hold conflict is inventory only': () => false });
}

export function burst() {
  const group = exec.vu.idInTest - 1;
  const start = group * groupSize;
  const sentAt = Date.now();
  const requests = Array.from({ length: groupSize }, (_, local) => [
    'POST', `${base}/api/v1/waiting-room/join`, JSON.stringify({ eventSessionId: session }),
    params(customers[start + local], 'wr09_join'),
  ]);
  const responses = http.batch(requests);
  const selected = [];
  const leave = [];
  for (let local = 0; local < groupSize; local++) {
    const response = responses[local];
    joinLatency.add(response.timings.duration);
    const result = assertResponse(response, 'wr09_join', [200]);
    if (response.status !== 200) continue;
    const data = result.data || {};
    const correctMode = data.mode === (mode === 'Active' ? 'Waiting' : 'Direct');
    check(response, { 'join mode matches policy': () => correctMode });
    if (!correctMode) { technical.add(true, { endpoint: 'wr09_join_mode' }); continue; }
    joins.add(1);
    const customer = { index: start + local, token: customers[start + local],
      queueId: data.queueId, started: sentAt };
    if (local < followedPerGroup) selected.push(customer);
    else if (mode === 'Active') leave.push(customer);
  }
  if (mode === 'Active') {
    const deletions = http.batch(leave.map(customer => [
      'DELETE', `${base}/api/v1/waiting-room/${customer.queueId}`, null,
      params(customer.token, 'wr09_abandon'),
    ]));
    for (const response of deletions) {
      assertResponse(response, 'wr09_abandon', [204]);
      if (response.status === 204) abandoned.add(1);
    }
  } else {
    for (const customer of selected) attemptHold(customer);
    return;
  }

  let pending = selected;
  for (let poll = 0; poll < 120 && pending.length > 0; poll++) {
    sleep(3 + Math.random() * 2);
    const statuses = http.batch(pending.map(customer => [
      'GET', `${base}/api/v1/waiting-room/status?queueId=${customer.queueId}`, null,
      params(customer.token, 'wr09_status'),
    ]));
    const waiting = [];
    for (let i = 0; i < statuses.length; i++) {
      const response = statuses[i];
      statusLatency.add(response.timings.duration);
      const result = assertResponse(response, 'wr09_status', [200]);
      if (response.status !== 200) continue;
      const state = result.data || {};
      const customer = pending[i];
      if (state.status === 'Waiting') { waiting.push(customer); continue; }
      if (state.status === 'Admitted' && state.admissionToken) {
        admitted.add(1);
        decisionTime.add(Date.now() - customer.started);
        customer.admissionToken = state.admissionToken;
        attemptHold(customer);
        continue;
      }
      technical.add(true, { endpoint: 'wr09_status_state' });
      check(response, { 'status waits or admits': () => false });
    }
    pending = waiting;
  }
  if (pending.length > 0) {
    technical.add(true, { endpoint: 'wr09_undecided' });
    check(null, { 'all followed customers receive a decision': () => false });
  }
}

export function handleSummary(data) {
  return { '/reports/summary.json': JSON.stringify(data, null, 2) };
}
