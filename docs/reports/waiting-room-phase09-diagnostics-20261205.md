# Waiting Room Phase 09 — diagnostic Active pilot, 05/12/2026

This is one isolated **diagnostic pilot** using the scale profile, not a new three-pair acceptance campaign. The candidate image was built from a dirty working tree at revision `a044c20` with the opt-in timing changes; image ID `sha256:b2f59e19b1ee54d23fc7462c890caddaf61d91a2e6234331ad34a1816f41b97a`. The run directory is ignored local artifact `artifacts/waiting-room/20261205t042406474z-active/`. It used 5,000 offered joins, three API replicas, 25 grants/s and the same resource limits as the December scale campaign. Run with:

```powershell
./scripts/Invoke-WaitingRoomLoad.ps1 -Profile scale -Mode Active -Arrivals 5000 -GrantsPerSecond 25 -ApiReplicas 3 -Diagnostics
node scripts/Analyze-WaitingRoomPhase09Timings.mjs artifacts/waiting-room/20261205t042406474z-active
```

Correctness passed: 5,000 joins, 1,000 admissions, 4,000 intentional abandons, 50 Holds, 950 expected inventory conflicts, zero technical errors, failed checks, dropped iterations, invariant violations or remaining queue entries. Nginx and API logs matched by correlation ID for all 5,000 joins and 11,268 status reads. The timing table below uses per-stream empirical p95; figures from different rows must not be subtracted as if they were the same request.

| Join timing | p95 |
| --- | ---: |
| k6 HTTP duration | 19.49 s |
| Nginx request | 18.01 s |
| API full request | 15.35 s |
| Nginx request minus matched API request | 6.67 s |
| API local identity synchronization | 8.17 s |
| Join session read (EF await) | 7.29 s |
| Join policy read (EF await) | 6.07 s |
| Join abuse check | 385 ms |
| Join Redis operation | 338 ms |

| Status timing | p95 |
| --- | ---: |
| k6 HTTP duration | **885 ms** |
| Nginx request | 863 ms |
| API full request | 697 ms |
| API local identity synchronization | 310 ms |
| Status Redis operation | 81 ms |
| Status sale-state check | 60 ms |

Join p95 was below the locked 30 s local gate, but status p95 exceeded its 500 ms gate. This single pilot cannot replace the three independent pairs or prove the diagnostic logging has no overhead. `pg_stat_statements` recorded mean execution of 0.16 ms for the user read, 0.51 ms for the session read and 0.21 ms for the policy read, while the application awaits were much longer. The await timing includes connection acquisition and scheduling, so it does not identify which component caused that wait. One `docker stats` snapshot during the burst showed PostgreSQL near its 2 CPU limit and the three API replicas near their 1 CPU limits; continuous sampling was not captured. The matched Nginx-to-API gap includes time before the API timing middleware and response transfer, and needs further isolation before attribution.

Next investigation: measure connection acquisition and runtime scheduling under the same burst, reduce per-join database work only after locating the wait, then rerun a diagnostic pilot and the locked three-pair campaign with identical inputs across modes. Keep Phase 09 open until every run meets its correctness and latency gates.

Raw evidence SHA-256: `raw.json.gz` `bb335b7ae24d84a452f7da4428b5ff9825e4960cd053557f424f94a8daead3de`; `services.log` `b5fcd041aa87def8cab0b28902b58e0c053c363222f06032daa1314fb43ad3d8`; `manifest.json` `9a1def4aeab4209c9cadae57b4ec745226cf5069d2057c9c58303009a5385468`.
