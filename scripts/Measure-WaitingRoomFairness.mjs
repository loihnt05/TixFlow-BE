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