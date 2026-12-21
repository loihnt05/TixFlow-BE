# TixFlow DVWR-P8 — Rust Reference Benchmark & Cross-Verification Harness

This directory hosts the `DVWR-P8` high-speed Rust benchmark suite used to:
1. Reproduce all **27 combinations × 1,000 seeds = 27,000 Deterministic Simulation Testing (DST)** runs from Koopmans (2024), *Distributed Virtual Waiting Room* (Table 6.1 & Appendix A.2), using the upstream Rust reference (`https://github.com/zegevlier/waitingroom`, branch `live-testing`, pinned commit `3d1fbeb536187937a2a0e1262352539c28b2e5e6`).
2. Reproduce the **Live Multi-Node Benchmark** (Table 6.2: **3 / 8 / 16 nodes**, **5,000 users**, **500 concurrent**, **3 independent runs per configuration**) on both:
   - Upstream Rust `waitingroom-http` (`--target rust-direct`)
   - TixFlow .NET 8 `TixFlow.WaitingRoom.Node` (`--target tixflow-node`)
   using the exact same unified Rust async load generator (`harness/`).
3. Cross-verify fairness (**Normalized Kendall-Tau** $\tau \le 0.005$ under both strict inversion and Koopmans tie-sensitive definitions), throughput (`users/s`), HTTP tail latency (`p50/p95/p99`), CPU utilization, and cluster RAM footprint.

## Layout

- `harness/` — Standalone Rust crate (`dvwr-load-harness`, tracked in Git) implementing the unified async `tokio`/`reqwest` load generator and dual-definition Kendall-Tau verifier.
- `upstream/` — *(Git-ignored)* Clean checkout of `zegevlier/waitingroom` at pinned commit `3d1fbeb536187937a2a0e1262352539c28b2e5e6`, cloned automatically by `scripts/Run-DvwrRustDstBenchmark.ps1`.
- `dst-rerun/` & `live-runs/` — *(Git-ignored)* Scratch directories for raw `.jsonl` and per-run `.json` outputs.

## Reproducing the Benchmarks

```powershell
# 1. Run full 27,000-run Rust DST reproduction (Table 6.1 & Appendix A.2)
powershell -ExecutionPolicy Bypass -File scripts\Run-DvwrRustDstBenchmark.ps1

# 2. Build the unified Rust cross-load harness
Push-Location benchmarks\rust-waitingroom\harness
cargo test
cargo build --release
Pop-Location

# 3. Run 3 / 8 / 16-node live benchmarks (Rust reference vs TixFlow .NET 8, 5,000 users, 500 concurrent, 3 runs each)
powershell -ExecutionPolicy Bypass -File scripts\Run-DvwrCrossLiveBenchmark.ps1
```

## Reports

- Consolidated analysis & cross-comparison tables: [docs/reports/dvwr-rust-benchmark.md](../../docs/reports/dvwr-rust-benchmark.md)
- Raw 27,000-run DST summary CSV: [docs/reports/dvwr-rust-dst-results.csv](../../docs/reports/dvwr-rust-dst-results.csv)
- Raw 3/8/16-node live benchmark CSV: [docs/reports/dvwr-rust-live-results.csv](../../docs/reports/dvwr-rust-live-results.csv)
