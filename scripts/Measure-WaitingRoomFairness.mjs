#!/usr/bin/env node
/**
 * Computes normalized Kendall-Tau FIFO fairness distance (Kendall, 1938; Koopmans, 2024)
 * from waiting-room admission observations (JSON array or JSONL file).
 */
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

export const DEFAULT_TARGET_TAU = 0.005;

function mergeSortAndCount(arr, buf, left, right) {
  if (left >= right) return 0;
  const mid = left + ((right - left) >> 1);
  let count = mergeSortAndCount(arr, buf, left, mid);
  count += mergeSortAndCount(arr, buf, mid + 1, right);
  let i = left;
  let j = mid + 1;
  let k = left;
  while (i <= mid && j <= right) {
    if (arr[i] <= arr[j]) {
      buf[k++] = arr[i++];
    } else {
      buf[k++] = arr[j++];
      count += mid - i + 1;
    }
  }
  while (i <= mid) buf[k++] = arr[i++];
  while (j <= right) buf[k++] = arr[j++];
  for (let idx = left; idx <= right; idx++) arr[idx] = buf[idx];
  return count;
}
export function computeKendallTau(observations, targetTau = DEFAULT_TARGET_TAU) {
  if (!Array.isArray(observations)) {
    throw new TypeError("observations must be an array");
  }
  if (typeof targetTau !== "number" || Number.isNaN(targetTau) || targetTau < 0 || targetTau > 1) {
    throw new RangeError("targetTau must be a number in [0, 1]");
  }

  const normalized = observations.map((item, idx) => {
    const entryId = String(item.entryId ?? item.queueId ?? item.subject ?? "");
    const joinedAtOrder = Number(item.joinedAtOrder ?? item.joinedAtUnixMs ?? item.joinSequence);
    const admittedAtOrder = Number(item.admittedAtOrder ?? item.admittedAtUnixMs ?? item.admissionOrder);
    if (!entryId || !Number.isFinite(joinedAtOrder) || !Number.isFinite(admittedAtOrder)) {
      throw new Error(`Invalid observation at index ${idx}`);
    }
    return { entryId, joinedAtOrder, admittedAtOrder };
  });

  const n = normalized.length;
  if (n < 2) {
    return {
      sampleSize: n,
      discordantPairs: 0,
      totalPairs: 0,
      normalizedTau: 0,
      maxBackwardDisplacement: 0,
      targetTau,
      meetsTarget: true,
    };
  }

  const joinSorted = [...normalized].sort(
    (a, b) => a.joinedAtOrder - b.joinedAtOrder || a.entryId.localeCompare(b.entryId),
  );
  const rankById = new Map();
  for (let i = 0; i < n; i++) {
    if (rankById.has(joinSorted[i].entryId)) {
      throw new Error(`Duplicate entryId: ${joinSorted[i].entryId}`);
    }
    rankById.set(joinSorted[i].entryId, i);
  }

  const exitSorted = [...normalized].sort(
    (a, b) =>
      a.admittedAtOrder - b.admittedAtOrder ||
      a.joinedAtOrder - b.joinedAtOrder ||
      a.entryId.localeCompare(b.entryId),
  );

  const ranks = new Int32Array(n);
  let maxBackwardDisplacement = 0;
  for (let i = 0; i < n; i++) {
    const joinRank = rankById.get(exitSorted[i].entryId);
    ranks[i] = joinRank;
    const displacement = i - joinRank;
    if (displacement > maxBackwardDisplacement) {
      maxBackwardDisplacement = displacement;
    }
  }

  const discordantPairs = mergeSortAndCount(ranks, new Int32Array(n), 0, n - 1);
  const totalPairs = (n * (n - 1)) / 2;
  const normalizedTau = totalPairs === 0 ? 0 : discordantPairs / totalPairs;

  return {
    sampleSize: n,
    discordantPairs,
    totalPairs,
    normalizedTau,
    maxBackwardDisplacement,
    targetTau,
    meetsTarget: normalizedTau <= targetTau,
  };
}
export function parseObservationsText(rawText) {
  const trimmed = rawText.trim();
  if (!trimmed) return [];
  if (trimmed.startsWith("[")) {
    return JSON.parse(trimmed);
  }
  return trimmed
    .split(/\r?\n/)
    .map((line) => line.trim())
    .filter(Boolean)
    .map((line) => JSON.parse(line));
}
function main(argv) {
  const args = argv.slice(2);
  if (args.length === 0 || args.includes("--help") || args.includes("-h")) {
    console.error("Usage: node scripts/Measure-WaitingRoomFairness.mjs <input.json|jsonl> [--target-tau 0.005]");
    process.exit(args.length === 0 ? 1 : 0);
  }

  let inputPath = null;
  let targetTau = DEFAULT_TARGET_TAU;
  for (let i = 0; i < args.length; i++) {
    if (args[i] === "--target-tau") {
      targetTau = Number(args[++i]);
    } else if (!inputPath) {
      inputPath = args[i];
    }
  }

  if (!inputPath) {
    throw new Error("Missing input file path.");
  }

  const raw = fs.readFileSync(path.resolve(inputPath), "utf8");
  const observations = parseObservationsText(raw);
  const report = computeKendallTau(observations, targetTau);
  console.log(JSON.stringify(report, null, 2));
  process.exit(report.meetsTarget ? 0 : 2);
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main(process.argv);
}