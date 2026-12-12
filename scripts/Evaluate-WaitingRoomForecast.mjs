import { readFile } from 'node:fs/promises';
import { pathToFileURL } from 'node:url';

const fields = ['Joins', 'Status', 'Holds'];

export function evaluate(rows, alertJoinsPerSecond = 100) {
  if (!Number.isFinite(alertJoinsPerSecond) || alertJoinsPerSecond <= 0)
    throw new Error('Alert threshold must be positive');
  const samples = rows.map(row => row.Properties ?? row)
    .filter(row => row.SessionId && row.WindowEndUtc && row.ModelVersion)
    .map(row => ({ ...row, at: Date.parse(row.WindowEndUtc) }))
    .filter(row => Number.isFinite(row.at))
    .sort((a, b) => a.at - b.at);
  const seen = new Set();
  const unique = samples.filter(row => {
    const key = `${row.SessionId}:${Math.round(row.at / 30000)}`;
    if (seen.has(key)) return false;
    seen.add(key);
    return true;
  });
  const versions = new Set(samples.map(sample => sample.ModelVersion));
  if (versions.size > 1) throw new Error('Evaluate one model version at a time');
  const errors = Object.fromEntries(fields.map(field => [field, []]));
  const actuals = Object.fromEntries(fields.map(field => [field, []]));
  let paired = 0;
  let truePositive = 0;
  let falsePositive = 0;
  let falseNegative = 0;
  let recommendationsBelowApplied = 0;
  let recommendationSamples = 0;
  for (const sample of unique) {
    const future = unique.find(row => row.SessionId === sample.SessionId
      && row.ModelVersion === sample.ModelVersion
      && Math.abs(row.at - sample.at - 60000) <= 10000);
    if (!future) continue;
    const points = fields.map(field => {
      const predicted = Number(sample[`Forecast${field}PerSecond`]);
      const actual = (Number(future[`Previous${field}`]) + Number(future[`Latest${field}`])) / 60;
      return { field, predicted, actual };
    });
    if (points.some(point => !Number.isFinite(point.predicted) || !Number.isFinite(point.actual)
        || point.predicted < 0 || point.actual < 0)) continue;
    paired++;
    const recommended = Number(sample.RecommendedGrantsPerSecond);
    const applied = Number(sample.AppliedGrantsPerSecond);
    if (Number.isFinite(recommended) && Number.isFinite(applied)
        && recommended >= 0 && applied >= 0) {
      recommendationSamples++;
      if (recommended < applied) recommendationsBelowApplied++;
    }
    const predictedHigh = points[0].predicted >= alertJoinsPerSecond;
    const actualHigh = points[0].actual >= alertJoinsPerSecond;
    if (predictedHigh && actualHigh) truePositive++;
    else if (predictedHigh) falsePositive++;
    else if (actualHigh) falseNegative++;
    for (const { field, predicted, actual } of points) {
      errors[field].push(Math.abs(predicted - actual));
      actuals[field].push(actual);
    }
  }
  const metrics = Object.fromEntries(fields.map(field => {
    const absoluteError = errors[field].reduce((sum, value) => sum + value, 0);
    const actualSum = actuals[field].reduce((sum, value) => sum + value, 0);
    return [field.toLowerCase(), { maeRps: paired ? absoluteError / paired : null,
      wape: actualSum > 0 ? absoluteError / actualSum : null }];
  }));
  return { modelVersion: samples[0]?.ModelVersion ?? null, samples: unique.length,
    pairedOneMinute: paired, metrics,
    alert: { thresholdJoinsPerSecond: alertJoinsPerSecond, truePositive, falsePositive, falseNegative,
      precision: truePositive + falsePositive > 0 ? truePositive / (truePositive + falsePositive) : null,
      recall: truePositive + falseNegative > 0 ? truePositive / (truePositive + falseNegative) : null },
    advisory: { pairedSamples: recommendationSamples, recommendationsBelowApplied } };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  if (!process.argv[2]) throw new Error('Usage: node scripts/Evaluate-WaitingRoomForecast.mjs <serilog-jsonl> [alert-joins-per-second]');
  const lines = (await readFile(process.argv[2], 'utf8')).split(/\r?\n/).filter(Boolean);
  const rows = lines.map(line => JSON.parse(line));
  console.log(JSON.stringify(evaluate(rows, process.argv[3] ? Number(process.argv[3]) : 100), null, 2));
}
