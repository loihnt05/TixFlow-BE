import fs from 'node:fs';
import path from 'node:path';
import zlib from 'node:zlib';
import readline from 'node:readline';

const directory = process.argv[2];
if (!directory) throw new Error('Usage: node scripts/Analyze-WaitingRoomPhase09Timings.mjs <run directory>');

const samples = new Map();
const apiJoins = new Map();
const nginxJoins = [];
const apiStatuses = new Map();
const nginxStatuses = [];
const add = (name, value) => {
  if (!Number.isFinite(value)) return;
  if (!samples.has(name)) samples.set(name, []);
  samples.get(name).push(value);
};

for (const line of fs.readFileSync(path.join(directory, 'services.log'), 'utf8').split(/\r?\n/)) {
  const start = line.indexOf(' | {');
  if (start < 0) continue;
  let entry;
  try { entry = JSON.parse(line.slice(start + 3)); } catch { continue; }
  if (line.startsWith('nginx-1') && ['join', 'status'].includes(entry.route)) {
    const isJoin = entry.route === 'join';
    (isJoin ? nginxJoins : nginxStatuses).push(entry);
    const prefix = isJoin ? 'nginx' : 'nginxStatus';
    add(`${prefix}RequestMs`, entry.request_time * 1000);
    add(`${prefix}UpstreamMs`, Number(entry.upstream_response_time) * 1000);
    add(`${prefix}ConnectMs`, Number(entry.upstream_connect_time) * 1000);
    continue;
  }
  const fields = entry.Properties ?? {};
  if (fields.Route === '/api/v1/waiting-room/join') {
    apiJoins.set(fields.CorrelationId, fields.ElapsedMs);
    add('apiJoinMs', fields.ElapsedMs);
  }
  if (fields.Route === '/api/v1/waiting-room/status') {
    apiStatuses.set(fields.CorrelationId, fields.ElapsedMs);
    add('apiStatusMs', fields.ElapsedMs);
  }
  if (entry.MessageTemplate?.startsWith('WaitingRoomTiming join')) {
    for (const name of ['SessionDbMs', 'PolicyDbMs', 'AbuseMs', 'RedisMs'])
      add(`join${name}`, fields[name]);
  }
  if (entry.MessageTemplate?.startsWith('WaitingRoomTiming identity')
      && fields.Path === '/api/v1/waiting-room/join') add('joinIdentityMs', fields.ElapsedMs);
  if (entry.MessageTemplate?.startsWith('WaitingRoomTiming status')) {
    add('statusRedisMs', fields.RedisMs);
    add('statusSaleDbMs', fields.SaleDbMs);
  }
  if (entry.MessageTemplate?.startsWith('WaitingRoomTiming identity')
      && fields.Path === '/api/v1/waiting-room/status') add('statusIdentityMs', fields.ElapsedMs);
}

let matchedJoins = 0;
for (const entry of nginxJoins) {
  const apiMs = apiJoins.get(entry.correlation_id);
  if (apiMs === undefined) continue;
  matchedJoins++;
  add('nginxMinusApiMs', entry.request_time * 1000 - apiMs);
}
let matchedStatuses = 0;
for (const entry of nginxStatuses) {
  const apiMs = apiStatuses.get(entry.correlation_id);
  if (apiMs === undefined) continue;
  matchedStatuses++;
  add('nginxStatusMinusApiMs', entry.request_time * 1000 - apiMs);
}

const stream = fs.createReadStream(path.join(directory, 'raw.json.gz')).pipe(zlib.createGunzip());
for await (const line of readline.createInterface({ input: stream })) {
  if (!line) continue;
  const point = JSON.parse(line);
  if (point.type !== 'Point' || !['wr09_join', 'wr09_status'].includes(point.data.tags?.name)) continue;
  const prefix = point.data.tags.name === 'wr09_join' ? 'client' : 'clientStatus';
  const names = {
    http_req_duration: `${prefix}RequestMs`,
    http_req_waiting: `${prefix}WaitingMs`,
    http_req_connecting: `${prefix}ConnectingMs`,
  };
  if (names[point.metric]) add(names[point.metric], point.data.value);
}

const percentile = (sorted, fraction) => sorted[Math.ceil(sorted.length * fraction) - 1];
const timing = values => {
  values.sort((a, b) => a - b);
  return { count: values.length, p50Ms: percentile(values, 0.5),
    p95Ms: percentile(values, 0.95), p99Ms: percentile(values, 0.99), maxMs: values.at(-1) };
};
const report = { run: path.basename(path.resolve(directory)),
  matchedJoins, nginxJoins: nginxJoins.length, apiJoins: apiJoins.size,
  matchedStatuses, nginxStatuses: nginxStatuses.length, apiStatuses: apiStatuses.size,
  timings: Object.fromEntries([...samples].map(([name, values]) => [name, timing(values)])) };
process.stdout.write(`${JSON.stringify(report, null, 2)}\n`);
