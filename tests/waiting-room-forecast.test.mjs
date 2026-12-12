import test from 'node:test';
import assert from 'node:assert/strict';
import { evaluate } from '../scripts/Evaluate-WaitingRoomForecast.mjs';

const base = { SessionId: 'sale-a', ModelVersion: 'baseline-trend-v1',
  PreviousJoins: 30, LatestJoins: 30, PreviousStatus: 60, LatestStatus: 60,
  PreviousHolds: 6, LatestHolds: 6, ForecastJoinsPerSecond: 1,
  ForecastStatusPerSecond: 2, ForecastHoldsPerSecond: .2 };

test('pairs only a future window of the same sale and model', () => {
  const rows = [
    { Properties: { ...base, WindowEndUtc: '2026-12-06T00:00:00Z' } },
    { Properties: { ...base, SessionId: 'sale-b', WindowEndUtc: '2026-12-06T00:01:00Z' } },
    { Properties: { ...base, WindowEndUtc: '2026-12-06T00:01:00Z' } },
  ];
  const result = evaluate(rows);
  assert.equal(result.pairedOneMinute, 1);
  assert.equal(result.metrics.joins.maeRps, 0);
  assert.equal(result.metrics.status.wape, 0);
});

test('does not report accuracy without future observations', () => {
  const result = evaluate([{ ...base, WindowEndUtc: '2026-12-06T00:00:00Z' }]);
  assert.equal(result.pairedOneMinute, 0);
  assert.equal(result.metrics.joins.maeRps, null);
});

test('rejects mixed versions in one evaluation', () => {
  assert.throws(() => evaluate([
    { ...base, WindowEndUtc: '2026-12-06T00:00:00Z' },
    { ...base, ModelVersion: 'candidate-v2', WindowEndUtc: '2026-12-06T00:01:00Z' },
  ]), /one model version/);
});

test('reports missed high-traffic windows separately from accuracy', () => {
  const first = { ...base, WindowEndUtc: '2026-12-06T00:00:00Z', ForecastJoinsPerSecond: .5 };
  const future = { ...base, WindowEndUtc: '2026-12-06T00:01:00Z',
    PreviousJoins: 60, LatestJoins: 60 };
  const result = evaluate([first, future], 1);
  assert.equal(result.alert.falseNegative, 1);
  assert.equal(result.alert.recall, 0);
  assert.equal(result.alert.precision, null);
});

test('counts duplicate replica logs once', () => {
  const first = { ...base, WindowEndUtc: '2026-12-06T00:00:00Z' };
  const future = { ...base, WindowEndUtc: '2026-12-06T00:01:00Z' };
  const result = evaluate([first, { ...first, WindowEndUtc: '2026-12-06T00:00:01Z' }, future]);
  assert.equal(result.samples, 2);
  assert.equal(result.pairedOneMinute, 1);
});

test('counts advisory reductions without treating them as applied', () => {
  const first = { ...base, WindowEndUtc: '2026-12-06T00:00:00Z',
    AppliedGrantsPerSecond: 10, RecommendedGrantsPerSecond: 8 };
  const future = { ...base, WindowEndUtc: '2026-12-06T00:01:00Z' };
  const result = evaluate([first, future]);
  assert.equal(result.advisory.pairedSamples, 1);
  assert.equal(result.advisory.recommendationsBelowApplied, 1);
});
