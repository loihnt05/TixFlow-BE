import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import zlib from 'node:zlib';
import readline from 'node:readline';

const dir = process.argv[2];
if (!dir) throw new Error('Usage: node scripts/Summarize-WaitingRoomPhase09Soak.mjs <run directory>');
const read = name => JSON.parse(fs.readFileSync(path.join(dir, name), 'utf8').replace(/^\uFEFF/, ''));
const manifest = read('manifest.json');
const summary = read('summary.json');
const result = read('result.json');
const invariants = read('invariants.json');
const count = metric => summary.metrics?.[metric]?.values?.count ?? 0;
const value = (metric, key) => summary.metrics?.[metric]?.values?.[key] ?? null;
const limits = { statusP95Ms: 500, holdP95Ms: 3000,
  decisionP95Ms: 30000, paidToTicketP95Ms: 15000 };

const rawFile = path.join(dir, 'raw.json.gz');
const rawHash = crypto.createHash('sha256').update(fs.readFileSync(rawFile)).digest('hex');
const lines = readline.createInterface({ input: fs.createReadStream(rawFile).pipe(zlib.createGunzip()) });
let firstJoin = Infinity;
let lastJoin = -Infinity;
const joinStatuses = {};
for await (const line of lines) {
  if (!line) continue;
  const point = JSON.parse(line);
  if (point.type !== 'Point') continue;
  if (point.metric === 'wr_joins') {
    const time = Date.parse(point.data.time);
    firstJoin = Math.min(firstJoin, time);
    lastJoin = Math.max(lastJoin, time);
  }
  if (point.metric === 'http_req_duration' && point.data.tags?.name === 'wr_join') {
    const status = point.data.tags.status || '0';
    joinStatuses[status] = (joinStatuses[status] || 0) + 1;
  }
}

const counts = Object.fromEntries([
  ['joins', 'wr_joins'], ['admitted', 'wr_admitted'],
  ['holds', 'wr_holds_created'], ['conflicts', 'wr_capacity_conflicts'],
  ['paid', 'wr_paid_orders'], ['tickets', 'wr_tickets_issued'],
  ['rejected', 'wr_rejected'], ['expired', 'wr_expired'],
  ['undecided', 'wr_undecided'],
].map(([key, metric]) => [key, count(metric)]));
const latency = {
  statusP95Ms: value('wr_status_latency_ms', 'p(95)'),
  holdP95Ms: value('wr_hold_latency_ms', 'p(95)'),
  decisionP95Ms: value('wr_join_to_terminal_ms', 'p(95)'),
  paidToTicketP95Ms: value('wr_paid_to_ticket_ms', 'p(95)'),
};
const invariantErrors = Object.entries(invariants)
  .filter(([key, item]) => key !== 'inventory' && key !== 'paid_orders'
    && key !== 'tickets' && item !== 0).map(([key]) => key);
const inventory = invariants.inventory.find(item => item.ticket_type_id ===
  '80000000-0000-0000-0000-000000000003');
const correctnessPassed = manifest.profile === 'smoke' && manifest.mode === 'Active'
  && manifest.offeredArrivals === 1000 && manifest.arrivalWindowSeconds === 1800
  && manifest.grantsPerSecond === 5 && manifest.apiReplicas === 3
  && result.passed === true && result.queueRemaining === 0
  && counts.joins === 1000 && counts.admitted === 1000
  && counts.holds === 50 && counts.conflicts === 950
  && counts.paid === 50 && counts.tickets === 50
  && counts.rejected === 0 && counts.expired === 0 && counts.undecided === 0
  && value('wr_technical_errors', 'rate') === 0
  && value('checks', 'fails') === 0 && count('dropped_iterations') === 0
  && invariantErrors.length === 0 && invariants.paid_orders === 50
  && invariants.tickets === 50 && inventory?.held_quantity === 0
  && inventory.sold_quantity === 50 && joinStatuses['200'] === 1000;
const latencyPassed = Object.entries(limits).every(([key, max]) =>
  latency[key] !== null && latency[key] <= max);
const report = { runId: manifest.runId, image: manifest.image, limits,
  counts, latency, raw: { sha256: rawHash, joinStatuses,
    joinCompletionSpanMs: lastJoin - firstJoin },
  invariantErrors, correctnessPassed, latencyPassed,
  passed: correctnessPassed && latencyPassed };
fs.writeFileSync(path.join(dir, 'soak-audit.json'), `${JSON.stringify(report, null, 2)}\n`);
process.stdout.write(`${JSON.stringify(report, null, 2)}\n`);
if (!report.passed) process.exitCode = 1;
