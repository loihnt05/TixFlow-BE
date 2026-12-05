import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import zlib from 'node:zlib';
import readline from 'node:readline';

const campaign = process.argv[2];
if (!campaign) throw new Error('Usage: node scripts/Summarize-WaitingRoomPhase09.mjs <campaign directory>');
const read = (dir, name) => JSON.parse(fs.readFileSync(path.join(dir, name), 'utf8').replace(/^\uFEFF/, ''));
const status = read(campaign, 'status.json');
if (status.state !== 'measured' || !Array.isArray(status.runs) || status.runs.length !== 6)
  throw new Error('Campaign must contain three complete Active/Disabled pairs');
const limits = { joinP95Ms: 30000, statusP95Ms: 500, holdP95Ms: 5000,
  holdP99Ms: 10000, decisionP95Ms: 150000 };
const value = (summary, metric, key) => summary.metrics?.[metric]?.values?.[key] ?? null;
const identity = manifest => JSON.stringify(Object.fromEntries([
  'profile', 'offeredArrivals', 'grantsPerSecond', 'apiReplicas', 'identityPrewarmed', 'apiCpuEach',
  'apiMemoryBytesEach', 'postgresCpu', 'postgresMemoryBytes', 'redisCpu',
  'redisMemoryBytes', 'dataset',
  'image', 'diagnosticsEnabled', 'harnessInputs', 'imageInputs',
].map(key => [key, manifest[key]])));
const median = values => {
  const sorted = values.filter(Number.isFinite).sort((a, b) => a - b);
  if (!sorted.length) return null;
  const middle = Math.floor(sorted.length / 2);
  return sorted.length % 2 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
};

async function rawEvidence(file) {
  const hash = crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex');
  const reader = readline.createInterface({ input: fs.createReadStream(file).pipe(zlib.createGunzip()) });
  let first = Infinity, last = -Infinity, completed = 0;
  const joinStatuses = {};
  for await (const line of reader) {
    if (!line) continue;
    const point = JSON.parse(line);
    if (point.type !== 'Point') continue;
    if (point.metric === 'wr09_joins') {
      const time = Date.parse(point.data.time);
      first = Math.min(first, time);
      last = Math.max(last, time);
      completed++;
    }
    if (point.metric === 'http_req_duration' && point.data.tags?.name === 'wr09_join') {
      const status = point.data.tags.status || '0';
      joinStatuses[status] = (joinStatuses[status] || 0) + 1;
    }
  }
  return { sha256: hash, joinCompletionSpanMs: last - first, completed, joinStatuses };
}

const loaded = [];
for (const entry of status.runs) {
  const dir = entry.directory;
  const manifest = read(dir, 'manifest.json');
  const result = read(dir, 'result.json');
  const summary = read(dir, 'summary.json');
  const invariants = read(dir, 'invariants.json');
  const raw = await rawEvidence(path.join(dir, 'raw.json.gz'));
  const row = {
    pair: entry.pair, mode: entry.mode, directory: dir, runId: manifest.runId,
    resultPassed: result.passed, counts: result.scaleCounts, raw,
    joinP95Ms: value(summary, 'wr09_join_latency_ms', 'p(95)'),
    joinP99Ms: value(summary, 'wr09_join_latency_ms', 'p(99)'),
    statusP95Ms: value(summary, 'wr09_status_latency_ms', 'p(95)'),
    holdP95Ms: value(summary, 'wr09_hold_latency_ms', 'p(95)'),
    holdP99Ms: value(summary, 'wr09_hold_latency_ms', 'p(99)'),
    decisionP95Ms: value(summary, 'wr09_join_to_decision_ms', 'p(95)'),
    oversold: invariants.oversold,
    inventoryMismatch: invariants.inventory_mismatch,
    queueRemaining: result.queueRemaining,
  };
  row.correctnessPassed = manifest.profile === 'scale' && manifest.grantsPerSecond === 25
    && manifest.identityPrewarmed === true
    && result.passed === true && row.counts?.joins === 5000
    && row.counts?.admitted === (entry.mode === 'Active' ? 1000 : 0)
    && row.counts?.abandoned === (entry.mode === 'Active' ? 4000 : 0)
    && row.counts?.holds === 50 && row.counts?.conflicts === 950
    && row.counts?.technicalRate === 0 && row.counts?.failedChecks === 0
    && row.counts?.droppedIterations === 0 && row.oversold === 0
    && row.inventoryMismatch === 0 && row.queueRemaining === 0
    && raw.completed === 5000 && raw.joinStatuses['200'] === 5000;
  row.latencyPassed = row.joinP95Ms !== null && row.joinP95Ms <= limits.joinP95Ms
    && (entry.mode !== 'Active' || (row.statusP95Ms !== null
      && row.statusP95Ms <= limits.statusP95Ms
      && row.holdP95Ms !== null && row.holdP95Ms <= limits.holdP95Ms
      && row.holdP99Ms !== null && row.holdP99Ms <= limits.holdP99Ms
      && row.decisionP95Ms !== null && row.decisionP95Ms <= limits.decisionP95Ms));
  loaded.push({ manifest, row });
}
const rows = loaded.map(item => item.row);
const sameInputs = loaded.every(item => identity(item.manifest) === identity(loaded[0].manifest));
const pairsComplete = [1, 2, 3].every(pair => rows.filter(row => row.pair === pair && row.mode === 'Active').length === 1
  && rows.filter(row => row.pair === pair && row.mode === 'Disabled').length === 1);
const report = {
  limits, sameInputs, pairsComplete,
  correctnessPassed: sameInputs && pairsComplete && rows.every(row => row.correctnessPassed),
  latencyPassed: rows.every(row => row.latencyPassed),
  median: Object.fromEntries(['Active', 'Disabled'].map(mode => [mode, Object.fromEntries(
    ['joinP95Ms', 'statusP95Ms', 'holdP95Ms', 'holdP99Ms', 'decisionP95Ms']
      .map(key => [key, median(rows.filter(row => row.mode === mode).map(row => row[key]))]))])),
  runs: rows,
};
fs.writeFileSync(path.join(campaign, 'audit.json'), `${JSON.stringify(report, null, 2)}\n`);
process.stdout.write(`${JSON.stringify({ sameInputs, pairsComplete,
  correctnessPassed: report.correctnessPassed, latencyPassed: report.latencyPassed,
  median: report.median, runs: rows.map(row => ({ runId: row.runId, mode: row.mode,
    correctnessPassed: row.correctnessPassed, latencyPassed: row.latencyPassed })) }, null, 2)}\n`);
if (!report.correctnessPassed || !report.latencyPassed) process.exitCode = 1;
