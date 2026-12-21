import assert from "node:assert/strict";
import test from "node:test";
import {
  computeKendallTau,
  DEFAULT_TARGET_TAU,
  parseObservationsText,
} from "./Measure-WaitingRoomFairness.mjs";

test("perfect FIFO yields normalized tau = 0", () => {
  const rows = Array.from({ length: 100 }, (_, i) => ({
    queueId: `q-${i}`,
    joinedAtUnixMs: 1000 + i * 10,
    admittedAtUnixMs: 5000 + i * 25,
  }));
  const result = computeKendallTau(rows);
  assert.equal(result.sampleSize, 100);
  assert.equal(result.discordantPairs, 0);
  assert.equal(result.totalPairs, 4950);
  assert.equal(result.normalizedTau, 0);
  assert.equal(result.maxBackwardDisplacement, 0);
  assert.equal(result.meetsTarget, true);
});
test("fully reversed order yields normalized tau = 1", () => {
  const rows = [
    { entryId: "a", joinedAtOrder: 1, admittedAtOrder: 4 },
    { entryId: "b", joinedAtOrder: 2, admittedAtOrder: 3 },
    { entryId: "c", joinedAtOrder: 3, admittedAtOrder: 2 },
    { entryId: "d", joinedAtOrder: 4, admittedAtOrder: 1 },
  ];
  const result = computeKendallTau(rows);
  assert.equal(result.discordantPairs, 6);
  assert.equal(result.totalPairs, 6);
  assert.equal(result.normalizedTau, 1);
  assert.equal(result.maxBackwardDisplacement, 3);
  assert.equal(result.meetsTarget, false);
});
test("single adjacent swap on 500 entries stays well below Koopmans 0.005 target", () => {
  const rows = Array.from({ length: 500 }, (_, i) => ({
    entryId: `u-${i}`,
    joinedAtOrder: i,
    admittedAtOrder: i === 10 ? 11 : i === 11 ? 10 : i,
  }));
  const result = computeKendallTau(rows, DEFAULT_TARGET_TAU);
  assert.equal(result.discordantPairs, 1);
  assert.equal(result.totalPairs, 124750);
  assert.ok(result.normalizedTau < 0.00001);
  assert.equal(result.meetsTarget, true);
});
test("parseObservationsText handles both JSON array and JSONL formats", () => {
  const jsonl = '{"entryId":"1","joinedAtOrder":1,"admittedAtOrder":1}\n{"entryId":"2","joinedAtOrder":2,"admittedAtOrder":2}\n';
  assert.equal(parseObservationsText(jsonl).length, 2);
  const jsonArr = '[{"entryId":"1","joinedAtOrder":1,"admittedAtOrder":1}]';
  assert.equal(parseObservationsText(jsonArr).length, 1);
});

test("duplicate entryId throws clear error", () => {
  assert.throws(
    () =>
      computeKendallTau([
        { entryId: "dup", joinedAtOrder: 1, admittedAtOrder: 1 },
        { entryId: "dup", joinedAtOrder: 2, admittedAtOrder: 2 },
      ]),
    /Duplicate entryId/,
  );
});