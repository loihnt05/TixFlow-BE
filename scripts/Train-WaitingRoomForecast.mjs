import { createHash } from 'node:crypto';
import { readFile, writeFile } from 'node:fs/promises';

const horizons = [60, 300, 900];
const fields = [['joins', 'Joins'], ['statusReads', 'Status'], ['holds', 'Holds']];

export function trainingRows(rows, horizon) {
  const samples = rows.map(row => row.Properties ?? row)
    .filter(row => row.SessionId && Number.isFinite(Date.parse(row.WindowEndUtc)))
    .map(row => ({ ...row, at: Date.parse(row.WindowEndUtc) }))
    .sort((a, b) => a.at - b.at);
  const seen = new Set();
  const unique = samples.filter(row => {
    const key = `${row.SessionId}:${Math.round(row.at / 30000)}`;
    if (seen.has(key)) return false;
    seen.add(key);
    return true;
  });
  const result = [];
  for (const sample of unique) {
    const future = [];
    for (let elapsed = 30000; elapsed <= horizon * 1000; elapsed += 30000) {
      const found = unique.find(row => row.SessionId === sample.SessionId
        && Math.abs(row.at - sample.at - elapsed) <= 10000);
      if (!found) break;
      future.push(found);
    }
    if (future.length !== horizon / 30) continue;
    const metrics = {};
    for (const [name, label] of fields) {
      const previous = Number(sample[`Previous${label}`]);
      const latest = Number(sample[`Latest${label}`]);
      const total = future.reduce((sum, row) => sum + Number(row[`Latest${label}`]), 0);
      if (![previous, latest, total].every(value => Number.isFinite(value) && value >= 0)) break;
      const oldRate = previous / 30;
      const recentRate = latest / 30;
      metrics[name] = { x: [1, oldRate, recentRate, recentRate - oldRate], y: total / horizon };
    }
    if (Object.keys(metrics).length === fields.length) result.push({ sessionId: sample.SessionId, metrics });
  }
  return result;
}

export function fitRidge(samples, lambda = 1) {
  if (samples.length < 20) throw new Error('At least 20 complete training windows are required');
  const n = 4;
  const matrix = Array.from({ length: n }, () => Array(n + 1).fill(0));
  for (const { x, y } of samples) for (let i = 0; i < n; i++) {
    for (let j = 0; j < n; j++) matrix[i][j] += x[i] * x[j];
    matrix[i][n] += x[i] * y;
  }
  for (let i = 1; i < n; i++) matrix[i][i] += lambda;
  for (let i = 0; i < n; i++) {
    let pivot = i;
    for (let row = i + 1; row < n; row++)
      if (Math.abs(matrix[row][i]) > Math.abs(matrix[pivot][i])) pivot = row;
    [matrix[i], matrix[pivot]] = [matrix[pivot], matrix[i]];
    const divisor = matrix[i][i];
    if (Math.abs(divisor) < 1e-12) throw new Error('Training matrix is singular');
    for (let column = i; column <= n; column++) matrix[i][column] /= divisor;
    for (let row = 0; row < n; row++) if (row !== i) {
      const factor = matrix[row][i];
      for (let column = i; column <= n; column++) matrix[row][column] -= factor * matrix[i][column];
    }
  }
  const weights = matrix.map(row => row[n]);
  if (weights.some(value => !Number.isFinite(value) || Math.abs(value) > 1_000_000))
    throw new Error('Trained weights are out of range');
  return weights;
}

function baselineRate(x, horizon) {
  const level = .7 * x[2] + .3 * x[1];
  const trend = Math.max(-level * .5, Math.min(level * .5, x[3]));
  return Math.max(0, Math.min(level * 2, level + trend * horizon / 60));
}

export function train(trainRows, testRows) {
  const saleIds = rows => new Set(rows.map(row => (row.Properties ?? row).SessionId)
    .filter(id => typeof id === 'string' && id.length > 0));
  const versions = new Set([...trainRows, ...testRows]
    .map(row => (row.Properties ?? row).ModelVersion).filter(Boolean));
  if (versions.size > 1) throw new Error('Training and test samples must use one source model version');
  const trainSessions = saleIds(trainRows);
  const testSessions = saleIds(testRows);
  if ([...testSessions].some(id => trainSessions.has(id)))
    throw new Error('Training and test files must contain disjoint session IDs');
  if (trainSessions.size < 3 || testSessions.size < 2)
    throw new Error('Use at least three training sales and two held-out sales');
  const model = { version: `linear-v1-${createHash('sha256').update(JSON.stringify(trainRows)).digest('hex').slice(0, 12)}`,
    horizons: {} };
  const validation = {};
  for (const horizon of horizons) {
    const trainWindows = trainingRows(trainRows, horizon);
    const testWindows = trainingRows(testRows, horizon);
    if (testWindows.length < 5) throw new Error(`At least 5 held-out windows required for ${horizon}s`);
    if (new Set(trainWindows.map(row => row.sessionId)).size < 3
        || new Set(testWindows.map(row => row.sessionId)).size < 2)
      throw new Error(`Insufficient complete sales for ${horizon}s`);
    model.horizons[horizon] = {};
    validation[horizon] = { trainingWindows: trainWindows.length, testWindows: testWindows.length };
    for (const [name] of fields) {
      const weights = fitRidge(trainWindows.map(row => row.metrics[name]));
      model.horizons[horizon][name] = weights;
      validation[horizon][name] = { maeRps: testWindows.reduce((sum, row) => {
        const { x, y } = row.metrics[name];
        return sum + Math.abs(Math.max(0, x.reduce((value, feature, index) => value + feature * weights[index], 0)) - y);
      }, 0) / testWindows.length,
      baselineMaeRps: testWindows.reduce((sum, row) => {
        const { x, y } = row.metrics[name];
        return sum + Math.abs(baselineRate(x, horizon) - y);
      }, 0) / testWindows.length,
      wape: (() => {
        const actualSum = testWindows.reduce((sum, row) => sum + row.metrics[name].y, 0);
        if (actualSum === 0) return null;
        return testWindows.reduce((sum, row) => {
          const { x, y } = row.metrics[name];
          return sum + Math.abs(Math.max(0, x.reduce((value, feature, index) =>
            value + feature * weights[index], 0)) - y);
        }, 0) / actualSum;
      })() };
    }
  }
  model.training = { sourceModelVersion: [...versions][0] ?? null,
    trainingSales: trainSessions.size, heldOutSales: testSessions.size, validation };
  return { model, validation };
}

if (process.argv[1]?.endsWith('Train-WaitingRoomForecast.mjs')) {
  const [trainPath, testPath, modelPath] = process.argv.slice(2);
  if (!trainPath || !testPath || !modelPath)
    throw new Error('Usage: node scripts/Train-WaitingRoomForecast.mjs <train.jsonl> <test.jsonl> <model.json>');
  const parse = async path => (await readFile(path, 'utf8')).split(/\r?\n/).filter(Boolean).map(JSON.parse);
  const { model, validation } = train(await parse(trainPath), await parse(testPath));
  const regressions = horizons.flatMap(horizon => fields
    .filter(([name]) => validation[horizon][name].maeRps > validation[horizon][name].baselineMaeRps)
    .map(([name]) => `${horizon}s/${name}`));
  if (regressions.length) throw new Error(`Held-out model is worse than baseline: ${regressions.join(', ')}`);
  const modelJson = JSON.stringify(model, null, 2) + '\n';
  await writeFile(modelPath, modelJson, { flag: 'wx' });
  const sha256 = createHash('sha256').update(modelJson).digest('hex');
  console.log(JSON.stringify({ modelVersion: model.version, sha256, validation }, null, 2));
}
