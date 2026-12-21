import http from 'k6/http';
import { check, fail, sleep } from 'k6';
import exec from 'k6/execution';
import { SharedArray } from 'k6/data';
import { Counter, Rate, Trend } from 'k6/metrics';

// DVWR-P9 4-Variant Flash Sale & Chaos Failover benchmark:
// Variants: Disabled | RedisFifo | DistributedQpidStatic | DistributedQpidAi
// 5,000 joins (250 VUs x 20 customers) -> 1,000 followed buyers competing for 50 real GA tickets.
const customers = new SharedArray('phase09-customers', () => JSON.parse(open('/state/tokens.json')).customers);
const base = __ENV.BASE_URL || 'http://nginx:8080';
const variant = __ENV.DVWR_VARIANT || 'DistributedQpidStatic';
const mode = __ENV.WAITING_ROOM_MODE || (variant === 'Disabled' ? 'Disabled' : 'Active');
const arrivals = Number(__ENV.WAITING_ROOM_ARRIVALS || 5000);
const runId = __ENV.RUN_ID || 'dvwr-p9';
const chaosEnabled = (__ENV.CHAOS_ENABLED || 'false').toLowerCase() === 'true';
const groupSize = 20;
const followedPerGroup = 4;
const groups = arrivals / groupSize;
const session = '80000000-0000-0000-0000-000000000002';
const ticketType = '80000000-0000-0000-0000-000000000003';

if (!Number.isInteger(arrivals) || arrivals < 20 || arrivals > 5000 || !Number.isInteger(groups)) {
  throw new Error('WAITING_ROOM_ARRIVALS must be a multiple of 20 in [20, 5000]');
}

const joins = new Counter('wr09_joins');
const admitted = new Counter('wr09_admitted');
const fastPathGranted = new Counter('dvwr_fastpath_granted');
const abandoned = new Counter('wr09_abandoned');
const holds = new Counter('wr09_holds');
const conflicts = new Counter('wr09_capacity_conflicts');
const failoverRequeues = new Counter('dvwr_failover_requeues');
const chaosRetries = new Counter('dvwr_chaos_retries');
const surgeRegimeObs = new Counter('dvwr_regime_high_surge');
const lowRegimeObs = new Counter('dvwr_regime_low');
const technical = new Rate('wr09_technical_errors');

const joinLatency = new Trend('wr09_join_latency_ms', true);
const statusLatency = new Trend('wr09_status_latency_ms', true);
const holdLatency = new Trend('wr09_hold_latency_ms', true);
const decisionTime = new Trend('wr09_join_to_decision_ms', true);

export const options = {
  scenarios: {
    burst: {
      executor: 'per-vu-iterations',
      exec: 'burst',
      vus: groups,
      iterations: 1,
      maxDuration: '12m',
      gracefulStop: '30s',
    },
  },
  setupTimeout: '120s',
  batch: 20,
  batchPerHost: 20,
  summaryTrendStats: ['avg', 'min', 'med', 'max', 'p(95)', 'p(99)'],
  thresholds: {
    wr09_technical_errors: ['rate==0'],
    dropped_iterations: ['count==0'],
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
  const payload = JSON.stringify({
    eventSessionId: session,
    items: [{ ticketTypeId: ticketType, inventoryMode: 'GeneralAdmission', quantity: 1 }],
  });
  const response = http.post(
    `${base}/api/v1/holds`,
    payload,
    params(customer.token, 'wr09_hold', `${runId}-hold-${customer.index}`, customer.admissionToken, null),
  );
  holdLatency.add(response.timings.duration);
  const result = assertResponse(response, 'wr09_hold', [201, 409]);
  if (response.status === 201) {
    holds.add(1);
    return;
  }
  if (response.status === 409 && result.code === 'INSUFFICIENT_CAPACITY') {
    conflicts.add(1);
    return;
  }
  technical.add(true, { endpoint: 'wr09_hold_code' });
  check(response, { 'hold conflict is inventory only': () => false });
}

export function burst() {
  const group = exec.vu.idInTest - 1;
  const start = group * groupSize;
  // Spread the 5,000-join burst smoothly over 1.5s to preserve realistic arrival ordering
  if (groups > 1) {
    sleep((group / groups) * 1.5);
  }
  const sentAt = Date.now();

  const requests = Array.from({ length: groupSize }, (_, local) => [
    'POST',
    `${base}/api/v1/waiting-room/join`,
    JSON.stringify({ eventSessionId: session }),
    params(customers[start + local], 'wr09_join'),
  ]);

  const responses = http.batch(requests);
  const selected = [];
  const leave = [];

  for (let local = 0; local < groupSize; local++) {
    let response = responses[local];
    if (chaosEnabled && (response.status === 502 || response.status === 503 || response.status === 0)) {
      for (let retry = 0; retry < 5; retry++) {
        chaosRetries.add(1);
        sleep(0.3 + Math.random() * 0.4);
        response = http.post(
          `${base}/api/v1/waiting-room/join`,
          JSON.stringify({ eventSessionId: session }),
          params(customers[start + local], 'wr09_join'),
        );
        if (response.status === 200) break;
      }
    }

    joinLatency.add(response.timings.duration);
    const result = assertResponse(response, 'wr09_join', [200]);
    if (response.status !== 200) continue;

    const data = result.data || {};
    joins.add(1);

    if (data.trafficRegime === 'HighSurge') surgeRegimeObs.add(1);
    if (data.trafficRegime === 'Low') lowRegimeObs.add(1);

    const customer = {
      index: start + local,
      token: customers[start + local],
      queueId: data.queueId,
      ticket: data.ticket || null,
      admissionToken: data.admissionToken || null,
      fastPath: Boolean(data.fastPathGranted),
      direct: data.mode === 'Direct',
      started: sentAt,
    };

    if (customer.fastPath) {
      fastPathGranted.add(1);
    }

    if (local < followedPerGroup) {
      selected.push(customer);
    } else if (mode === 'Active' && !customer.direct && customer.queueId) {
      leave.push(customer);
    }
  }

  // Abandon non-followed queued users (preserves 5,000-join burst while bounding k6 polling memory)
  if (leave.length > 0) {
    const deletions = http.batch(
      leave.map((customer) => [
        'DELETE',
        `${base}/api/v1/waiting-room/${customer.queueId}`,
        null,
        params(customer.token, 'wr09_abandon', null, null, customer.ticket),
      ]),
    );
    for (const response of deletions) {
      if (chaosEnabled && (response.status === 502 || response.status === 503 || response.status === 0)) {
        chaosRetries.add(1);
        continue;
      }
      assertResponse(response, 'wr09_abandon', [204]);
      if (response.status === 204) abandoned.add(1);
    }
  }

  // Immediately process any Direct / FastPath buyers
  const pendingInit = [];
  for (const customer of selected) {
    if (customer.direct) {
      admitted.add(1);
      const now = Date.now();
      decisionTime.add(now - customer.started);
      if (customer.fastPath && customer.admissionToken && customer.admissionToken.startsWith('v1.')) {
        console.log(`DVWR_PASS ${customer.admissionToken}`);
      } else if (customer.fastPath) {
        console.log(`DVWR_FAIRNESS ${customer.started} ${now}`);
      }
      attemptHold(customer);
    } else {
      pendingInit.push(customer);
    }
  }

  let pending = pendingInit;
  for (let poll = 0; poll < 160 && pending.length > 0; poll++) {
    sleep(2.0 + Math.random() * 1.5);
    const statuses = http.batch(
      pending.map((customer) => [
        'GET',
        `${base}/api/v1/waiting-room/status?queueId=${customer.queueId}`,
        null,
        params(customer.token, 'wr09_status', null, null, customer.ticket),
      ]),
    );

    const waiting = [];
    for (let i = 0; i < statuses.length; i++) {
      const response = statuses[i];
      const customer = pending[i];

      if (chaosEnabled && (response.status === 502 || response.status === 503 || response.status === 0)) {
        chaosRetries.add(1);
        waiting.push(customer);
        continue;
      }

      statusLatency.add(response.timings.duration);
      const result = assertResponse(response, 'wr09_status', [200]);
      if (response.status !== 200) continue;

      const state = result.data || {};
      if (state.ticket) {
        customer.ticket = state.ticket;
      }
      if (state.requeuedOnFailover) {
        failoverRequeues.add(1);
      }
      if (state.trafficRegime === 'HighSurge') surgeRegimeObs.add(1);
      if (state.trafficRegime === 'Low') lowRegimeObs.add(1);

      if (state.status === 'Waiting') {
        waiting.push(customer);
        continue;
      }
      if (state.status === 'Admitted' && state.admissionToken) {
        admitted.add(1);
        const now = Date.now();
        decisionTime.add(now - customer.started);
        if (state.admissionToken.startsWith('v1.')) {
          console.log(`DVWR_PASS ${state.admissionToken}`);
        } else {
          console.log(`DVWR_FAIRNESS ${customer.started} ${now}`);
        }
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
