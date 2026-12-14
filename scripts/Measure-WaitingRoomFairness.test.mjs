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