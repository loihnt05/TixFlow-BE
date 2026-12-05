# Phase 09 — Waiting Room validation profile

**Measured outcome, 03/12/2026:** the three paired 5,000 join campaign passed all correctness checks, but failed the locked latency gate in two Active runs (status p95 619 ms; join p95 38.61 s). The separate 30 minute soak passed its correctness and latency gates. See [the scale report](reports/waiting-room-phase09-scale-20261203.md) for raw artifact references, fault checks, and remaining limits. Phase 09 remains open.

The [05/12 diagnostic Active pilot](reports/waiting-room-phase09-diagnostics-20261205.md) added matched Nginx/API request timing. Its status p95 still failed the 500 ms gate; it does not count toward the three-pair campaign.

This profile is isolated from the development stack. The first 5,000 join Active/Disabled pair on 02/12/2026 was a calibration pilot; it is not part of the three independent validation pairs below. The first formal campaign stopped after one join returned 503 in its fifth run and is retained as a failed artifact. A second pilot with Redis 1 CPU and 25 grants/s passed; the restarted campaign then stopped on one join 503 in its first run. A new image with a 3 second Redis command timeout exposed a fixture mismatch: the seed display name differed from the JWT, causing 5,000 first-login style upserts and client timeouts. The scale runner now aligns those names before load. The load generator starts 250 VUs together; each issues a batch of 20 joins, then follows four customers. The other 16 per VU deliberately abandon. In Active mode, exactly 1,000 selected customers must be admitted and attempt Hold. The 50 ticket inventory should produce 50 Holds and 950 inventory conflicts. In Disabled mode, the same 1,000 selected customers attempt Hold directly. This profile tests already logged-in, seeded users; first-login synchronization is outside this comparison.

The isolated scale overlay sets each API pool to 24 and Worker pool to 12, below PostgreSQL's 120 connection limit. It raises the join quota for the one k6 source IP to 100,000/minute, allocates 1 CPU/512 MiB per API, 2 CPU/1 GiB to PostgreSQL, 1 CPU/512 MiB to Redis, 1 CPU to Nginx, 2 CPU/2 GiB to k6, and uses a larger Nginx listen backlog. The earlier 2 CPU total API/1 CPU PostgreSQL local budget produced join client timeouts at 5,000; this larger fixed budget tests the target burst rather than silently changing resources between modes. These settings apply only to the experiment. Raw k6 points establish the actual arrival and completion span; `Arrivals=5000` is the offered count, not a promise that all 5,000 HTTP calls start in exactly one second.

## Locked local gates for the independent campaign

Run three Active/Disabled pairs sequentially, alternating order, at 25 grants/s. Every run must have the same image ID, source and harness hashes, dataset, hardware limits, offered joins, and grant rate. Each must have 5,000 successful joins, zero technical errors, zero failed checks, zero dropped iterations, 50 Holds, 950 expected inventory conflicts, no inventory/seat/ticket invariant violations, and an empty queue. Active runs must record 1,000 admissions and 4,000 deliberate abandons; Disabled runs have neither. The Redis capacity remains 500; the shared Lua grant rule and multi-host regression enforce it. Each run keeps raw k6, manifest, Compose, SQL, service log, invariants, and result artifacts.

Local latency targets for **this 5,000 join profile**, fixed before the restarted independent campaign: join p95 ≤30 s in both modes; Active status p95 ≤500 ms, Hold p95 ≤5 s and p99 ≤10 s, join→decision p95 ≤150 s. The 25 grant/s budget alone needs at least 40 seconds to admit 1,000 people; the decision target includes polling and queue drain. These targets are local acceptance criteria, not a production SLA. The earlier 100 join Hold p95 target of 3 s remains in its report and is not rewritten. The pilots informed profile sizing; only subsequent runs may validate these targets.

After the paired campaign, run a separate 30 minute Active soak with 1,000 arrivals spread over 1,800 seconds, three API replicas, 5 grants/s, and the purchase flow. Its gates are 1,000 joins/admissions, 50 Paid/Ticket, 950 inventory conflicts, zero technical errors/drops/invariant violations, empty queue, status p95 ≤500 ms, Hold p95 ≤3 s, join→decision p95 ≤30 s, and Paid→Ticket p95 ≤15 s. Do not count the shorter 10 minute soak from November as this run.

Redis restart, API controller restart, and Redis endpoint failure must preserve queue/FIFO, enforce capacity and fail closed. Run the named Testcontainers tests again on this source; document which failure modes those tests actually cover. A production rollout still needs a separate deployment rehearsal and operator approval.

Run from backend root with a known candidate image containing current `src` and migrations:

```powershell
./scripts/Invoke-WaitingRoomLoad.ps1 -Profile scale -Mode Active -Arrivals 5000 -GrantsPerSecond 25 -ApiReplicas 3 -CandidateImage <image> -Diagnostics
node scripts/Analyze-WaitingRoomPhase09Timings.mjs artifacts/waiting-room/<diagnostic-run-directory>
./scripts/Invoke-WaitingRoomPhase09Campaign.ps1 -CandidateImage <image> -Repetitions 3
node scripts/Summarize-WaitingRoomPhase09.mjs artifacts/waiting-room/<campaign-directory>
./scripts/Invoke-WaitingRoomLoad.ps1 -Profile smoke -Mode Active -Arrivals 1000 -ArrivalWindowSeconds 1800 -GrantsPerSecond 5 -ApiReplicas 3 -CandidateImage <image>
node scripts/Summarize-WaitingRoomPhase09Soak.mjs artifacts/waiting-room/<soak-run-directory>
```

Chạy pilot với `-Diagnostics` trước để phân tích; campaign nghiệm thu tiếp theo để Diagnostics tắt nhằm tránh overhead log dày đặc. Nếu chọn bật Diagnostics trong campaign, phải giữ cùng giá trị cho cả sáu run và ghi rõ overhead. `services.log` gồm API và Nginx: so sánh client `http_req_duration` với Nginx `request_time`, `upstream_response_time`, rồi ghép `correlation_id` với log HTTP API và các chặng `WaitingRoomTiming` (identity, Join DB/abuse/Redis, Status Redis/sale state). Nginx chỉ ghi loại route, status, thời gian và địa chỉ upstream nội bộ; không ghi URI, query, JWT hay body. Lấy thêm mẫu CPU/RAM liên tục trong lúc burst trước khi kết luận nguyên nhân tail latency. Không dùng log chẩn đoán của run mới để sửa kết quả đã đo ngày 02–03/12.
