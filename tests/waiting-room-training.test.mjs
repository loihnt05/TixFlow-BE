import test from 'node:test';
import assert from 'node:assert/strict';
import { fitRidge, train, trainingRows } from '../scripts/Train-WaitingRoomForecast.mjs';

function samples(session, length) {
  const start = Date.parse('2026-12-06T00:00:00Z');
  return Array.from({ length }, (_, index) => ({ SessionId: session,
    WindowEndUtc: new Date(start + index * 30000).toISOString(),
    PreviousJoins: 10 + index % 7, LatestJoins: 12 + index % 9,
    PreviousStatus: 20 + index % 11, LatestStatus: 22 + index % 13,
    PreviousHolds: 2 + index % 3, LatestHolds: 3 + index % 4 }));
}

test('builds future targets without using the current window as truth', () => {
  const rows = trainingRows(samples('train', 3), 60);
  assert.equal(rows.length, 1);
  assert.equal(rows[0].metrics.joins.y, (13 + 14) / 60);
});

test('ridge training produces finite coefficients', () => {
  const weights = fitRidge(Array.from({ length: 25 }, (_, index) =>
    ({ x: [1, index / 10, index / 8, index / 40], y: index / 6 })));
  assert.equal(weights.length, 4);
  assert.ok(weights.every(Number.isFinite));
});

test('training rejects sales shared with held-out evaluation', () => {
  assert.throws(() => train(samples('same', 70), samples('same', 50)), /disjoint session IDs/);
});

test('training returns all horizons with held-out errors', () => {
  const result = train(
    ['train-a', 'train-b', 'train-c'].flatMap(id => samples(id, 70)),
    ['test-a', 'test-b'].flatMap(id => samples(id, 50)));
  assert.deepEqual(Object.keys(result.model.horizons), ['60', '300', '900']);
  assert.ok(result.validation[900].joins.maeRps >= 0);
  assert.ok(result.validation[900].joins.wape >= 0);
  assert.equal(result.model.training.trainingSales, 3);
  assert.equal(result.model.training.heldOutSales, 2);
});

test('training needs more than one sale on each side', () => {
  assert.throws(() => train(samples('train', 70), samples('test', 50)), /three training sales/);
  assert.throws(() => train([...samples('train', 70), { ModelVersion: 'baseline-v1' },
    { SessionId: '', ModelVersion: 'baseline-v1' }], samples('test', 50)), /three training sales/);
});

test('short held-out sale cannot satisfy a long-horizon gate', () => {
  assert.throws(() => train(
    ['train-a', 'train-b', 'train-c'].flatMap(id => samples(id, 70)),
    [...samples('test-a', 50), ...samples('test-b', 3)]),
  /Insufficient complete sales for 300s/);
});

test('duplicate replica samples do not multiply training examples', () => {
  const rows = samples('sale', 4);
  assert.equal(trainingRows([...rows, { ...rows[1], WindowEndUtc: '2026-12-06T00:00:31Z' }], 60).length, 2);
});

test('training rejects mixed source model versions', () => {
  assert.throws(() => train(
    samples('train', 70).map(row => ({ ...row, ModelVersion: 'baseline-v1' })),
    samples('test', 50).map(row => ({ ...row, ModelVersion: 'candidate-v2' }))),
  /one source model version/);
});
