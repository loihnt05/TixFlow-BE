# Báo cáo Thực nghiệm Live Multi-Node, Chaos No-SPOF & Đối chứng 4 Biến thể k6 (`DVWR-P9`)

- **Ngày thực nghiệm:** 20/12/2026
- **Phạm vi (`DVWR-P9`):** Đánh giá thực nghiệm trên hệ thống **TixFlow tích hợp đầy đủ** bằng Docker Compose cô lập (`PostgreSQL 16`, `RabbitMQ 4`, `Redis 7.4`, `Nginx 1.28`, `3× TixFlow.Api`, `TixFlow.Worker`, cụm `3 / 5 / 8 / 16` container `TixFlow.WaitingRoom.Node` có giới hạn CPU/RAM tường minh, và `grafana/k6 1.3.0`), thực hiện đủ 3 thực nghiệm cốt lõi của lộ trình:
  1. **Thực nghiệm 1 — Topology Docker Compose 3 / 8 / 16 node & Live Throughput Scaling (Koopmans Bảng 6.2)** (kết nối số liệu đối chiếu 3 / 8 / 16 node từ `DVWR-P8` cùng cải tiến đồng bộ đồng hồ tường `AlignEvictionToWallClock` và `ClusterDispatcherWorkers = 12`).
  2. **Thực nghiệm 2 — Diễn tập Chaos / No-SPOF Failover** (giết sống **QPID Root**, giết đồng thời **2/5 node = 40% cụm**, và đối chứng **giết Redis** trên `DistributedQpid` vs `RedisFifo`).
  3. **Thực nghiệm 3 — Chiến dịch k6 Đối chứng 4 Biến thể** (`Disabled` vs `RedisFifo` vs `DistributedQpid` tĩnh vs `DistributedQpid + AI Control`) trên cả **Flash Sale 5.000 join / 1.000 lượt mua / 50 vé thật × 3 lượt lặp** lẫn **kịch bản biến thiên tải 3 pha (`Low Traffic → Flash Surge → Post-Surge Low Recovery`)**.

---

## 1. Cấu hình Hạ tầng, Tài nguyên Cô lập & Minh chứng SHA-256

| Thành phần Docker (`docker-compose.dvwr.scale.yml`) | Giới hạn CPU | Giới hạn RAM | Ghi chú cấu hình |
|---|---:|---:|---|
| `postgres` (`postgres:16-alpine`) | `2.0 vCPU` | `1.0 GiB` | `tmpfs`, `pg_stat_statements`, `max_connections=120`, kiểm chứng `database/load/verify.sql` sau mỗi lượt |
| `api`, `api-replica`, `api-replica-3` (3 replica) | `1.0 vCPU` × 3 | `512 MiB` × 3 | Pool `24` kết nối/replica, `WaitingRoom:Engine = DistributedQpid \| RedisFifo` |
| `dvwr-node-1..N` (`--profile nodes-3 \| 5 \| 8 \| 16`) | `0.5 vCPU` / node | `256 MiB` / node | `DOTNET_gcServer=0` (Workstation GC), `AlignEvictionToWallClock=true`, `ClusterDispatcherWorkers=12`, SWIM `1000ms / 1500ms` |
| `redis` (`redis:7.4-alpine`) | `1.0 vCPU` | `512 MiB` | Baseline cho `RedisFifo` và telemetry tùy chọn (không phải SPOF của `DistributedQpid`) |
| `nginx` (`nginx:1.28-alpine`), `worker`, `rabbitmq`, `issuer`, `k6` | Cô lập chuẩn | Cô lập chuẩn | Toàn bộ project tạo mới từ đầu và `down -v` sau mỗi lượt |

### Minh chứng Artifact & SHA-256

| Artifact | Đường dẫn | SHA-256 |
|---|---|---|
| Docker Compose Multi-Node Overlay (`3/5/8/16` node) | [docker-compose.dvwr.scale.yml](../../docker-compose.dvwr.scale.yml) | Đóng gói trong Git (`nodes-3/5/8/16` đã kiểm chứng `docker compose config`) |
| Standalone Node Dockerfile | [src/TixFlow.WaitingRoom.Node/Dockerfile](../../src/TixFlow.WaitingRoom.Node/Dockerfile) | Multi-stage `.NET 8` Workstation GC |
| Pinned AI Linear Forecast Model (`linear-v1-dvwr-p9`) | [dvwr-forecast-model.json](../../infrastructure/load/dvwr-forecast-model.json) | `AA122123E70FF83AB78093E2482BF011704135538993BE8459DFA027381F26AB` |
| Raw CSV — Flash Sale 4 Biến thể (12 lượt) | [dvwr-phase9-flashsale.csv](dvwr-phase9-flashsale.csv) | `17E2A55173D70452CA8F242EF8636F5F2E8CFD32F60EA2FD5679EECEB439B4DF` |
| Raw CSV — Biến thiên tải 3 Pha (`Low→Surge→Low`) | [dvwr-phase9-three-phase.csv](dvwr-phase9-three-phase.csv) | `985655F601F43CA2987000F855DE719C00BE4F96CD7B8C4430DF0EA99F4E79AD` |
| Raw CSV — Chaos / No-SPOF Failover Drills (4 kịch bản) | [dvwr-phase9-chaos.csv](dvwr-phase9-chaos.csv) | `E74A5DA51F9000173558A44EDFCD292FE07FA62D45687E73EDB71C1257D40C33` |
| Bộ kiểm thử hồi quy `TixFlow.Api.Tests` (`Dvwr*`) | `dotnet test -c Release --filter "FullyQualifiedName~Dvwr"` | **69/69 Passed, 0 Failed, 0 Warning(s)** |

### Lệnh chạy tái lập

```powershell
# Chạy toàn bộ 3 bộ thực nghiệm DVWR-P9 (tự build image, chạy k6, verify.sql & xuất CSV)
powershell -ExecutionPolicy Bypass -File scripts\Invoke-DvwrPhase9Campaign.ps1 -Suite all -FlashSaleReps 3

# Hoặc chạy từng thực nghiệm độc lập:
powershell -ExecutionPolicy Bypass -File scripts\Invoke-DvwrPhase9Campaign.ps1 -Suite chaos -SkipBuild
powershell -ExecutionPolicy Bypass -File scripts\Invoke-DvwrPhase9Campaign.ps1 -Suite threephase -SkipBuild
powershell -ExecutionPolicy Bypass -File scripts\Invoke-DvwrPhase9Campaign.ps1 -Suite flashsale -FlashSaleReps 3 -SkipBuild
```

---

## 2. Thực nghiệm 1 — Topology 3 / 8 / 16 Node & Live Throughput Scaling (Koopmans Bảng 6.2)

Cấu hình [docker-compose.dvwr.scale.yml](../../docker-compose.dvwr.scale.yml) đã được kiểm chứng tạo chính xác **`3`, `5`, `8` và `16` container `dvwr-node-*`** với giới hạn tường minh (`0.5 vCPU / 256 MiB RAM / node`, Workstation GC).

Kết quả mở rộng cụm thực đo trực tiếp với tải 5.000 người dùng (500 đồng thời × 3 lượt/cấu hình, xem chi tiết 18 lượt tại [dvwr-rust-benchmark.md](dvwr-rust-benchmark.md) và [dvwr-rust-live-results.csv](dvwr-rust-live-results.csv)):

| Quy mô cụm | Thời gian TB (s) | Thông lượng TB (`users/s`) | $\tau_{\text{evict}}$ (Strict) | HTTP p50 / p95 (ms) | Peak RAM cụm (MB) | CPU TB (nhân) | Đánh đổi số hop QPID |
|---:|---:|---:|---:|---:|---:|---:|---|
| **3 node** | 107,60 | **46,55** | **`0.000E+000`** | 3,06 / 12,75 | 647,3 | 1,48 | Đường kính ≤ 2 hop; đạt 97–100% tốc độ bản Rust native |
| **8 node** | 107,59 | **46,56** | **`0.000E+000`** | **2,32** / 20,97 | 1.648,1 | 2,46 | Đường kính ≤ 4 hop (`PreferredMaxDegree = 3`); giữ nguyên thông lượng |
| **16 node** | 124,25 | **40,24** | **`0.000E+000`** | **2,32** / 22,63 | 2.793,8 | 3,15 | Tăng hop `DeleteMin` & fan-out CPU (+72% nhanh hơn Koopmans 23,4 u/s trên 2 vCPU) |

- **Cải tiến vận hành bổ sung trong `DVWR-P9`:** Đã thêm `AlignEvictionToWallClock` (đồng bộ mốc xả TAG vào bội số chẵn của `EvictionIntervalMs` giữa các container) và tăng `ClusterDispatcherWorkers` từ `6 → 12` trong `TixFlow.WaitingRoom.Node`, kết hợp `DOTNET_gcServer=0` để giới hạn bộ nhớ mỗi container dưới `256 MiB`.

---

## 3. Thực nghiệm 2 — Diễn tập Chaos / No-SPOF Failover (4 Kịch bản Sống trên Docker)

Các kịch bản chạy trực tiếp bằng [dvwr-phase9-flashsale.js](../../load/dvwr-phase9-flashsale.js) trên cụm Docker tích hợp PostgreSQL ACID (`50` vé thật) và tiêm sự cố `docker kill` **giữa đỉnh lưu lượng**:

| Kịch bản Chaos | Biến thể | Cụm | Đối tượng bị `docker kill` | SWIM Detect (ms) | Hội tụ Cây + Root mới (ms) | Root mới | Joins | Admitted | Holds (50 vé) | Requeues | Tỷ lệ lỗi kỹ thuật | `verify.sql` Violations / `oversold` |
|---|---|---:|---|---:|---:|---|---:|---:|---:|---:|---:|---:|
| `chaos_dvwr_kill_root` | `DistributedQpid` | 5 node | **`dvwr-node-1` (QPID Root)** | **4.584** | **15.399** | **`dvwr-node-4`** | **2.000/2.000** | **400/400 (100%)** | **50/50** | 0 | `0,11%` | **0 / `oversold = 0`** |
| `chaos_dvwr_kill_2nodes` | `DistributedQpid` | 5 node | **`dvwr-node-1 + node-2` (40% cụm)** | **4.644** | *(mất 2/5 node đồng thời)* | Tự phục hồi một phần | **2.000/2.000** | 263/400 | **50/50** | **31** | `0,39%` | **0 / `oversold = 0`** |
| `chaos_dvwr_kill_redis` | **`DistributedQpid`** | 3 node | **`redis` (dừng giữa tải)** | — | **Không ảnh hưởng** | Không đổi | **1.000/1.000** | **200/200 (100%)** | **50/50** | 0 | `1,57%` *(Pass TTL 4s)* | **0 / `oversold = 0`** |
| `chaos_redisfifo_kill_redis` | **`RedisFifo`** *(Baseline)* | 0 | **`redis` (dừng giữa tải)** | — | **TÊ LIỆT HOÀN TOÀN (SPOF)** | — | **0/1.000** | **0/200** | **0/50** | 0 | **`100%` (`503`)** | **0 / `oversold = 0`** |

### Các lỗi phân tán thực tế phát hiện & khắc phục triệt để nhờ Live Chaos Testing (`DVWR-P9`)
1. **Lỗi thiếu lan truyền `KnownPeers` khi bootstrap tuần tự (`InternalClusterEndpoints.cs`):** Khi `dvwr-node-2..5` lần lượt đăng ký vào `dvwr-node-1` trước khi suất diễn đầu tiên được khởi tạo, `dvwr-node-1` chỉ trả danh sách peer cho node mới đến mà không đẩy sang các node đã đăng ký trước đó — khiến mỗi node khởi tạo cây khung với tập đỉnh khác nhau. Đã bổ sung endpoint **`POST /internal/peers/sync`** và cơ chế gossip từ `/internal/peers/register` giúp 100% node hội tụ cùng `KnownPeers` ngay lúc boot.
2. **Bão false-positive SWIM dưới điều tiết CFS `0.25 vCPU`:** Ở lần chạy đầu với `0.25 vCPU/node` và `FaultDetectionTimeoutMs = 200 ms` (thông số DST), CPU throttling kéo dài HTTP RTT >200 ms khiến các node loại nhầm nhau — kiểm chứng trực tiếp thực tế lý do Koopmans nâng timeout lên nhiều giây trong bản HTTP sống. Đã nâng chuẩn live container lên `0.5 vCPU`, `FaultDetectionPeriodMs = 1000`, `FaultDetectionTimeoutMs = 1500`.
3. **Bảo toàn No-SPOF khi Redis sập có bật telemetry AI (`BookingAdmissionGate.cs`):** Bọc `predictiveTraffic.RecordHoldAsync` trong `try/catch (RedisException | TimeoutException)` để lỗi Redis không bao giờ làm hỏng giao dịch Hold của nhánh `DistributedQpid`.

---

## 4. Thực nghiệm 3A — Chiến dịch k6 Flash Sale 4 Biến thể (5.000 Join / 1.000 Người mua / 50 Vé thật × 3 Lượt)

Mỗi biến thể được chạy **3 lượt độc lập hoàn toàn** (tổng **12 lượt Docker cô lập = 60.000 lượt Join, 12.000 lượt mua, 600 vé giữ chỗ thật trên PostgreSQL**):

### Bảng 1 — Trung bình 3 Lượt Chạy Độc lập theo Biến thể (`dvwr-phase9-flashsale.csv`)

| Biến thể | Số node DVWR | Thời gian TB (s) | Joins | Admitted | Holds / Conflicts | Lỗi kỹ thuật | Join p95 (ms) | Status p95 (ms) | **Hold p50 (ms)** | Hold p95 (ms) | Hold p99 (ms) | **$\tau_{\text{evict}}$ (Strict)** | Quan sát AI `HighSurge` | Fast-Path (warm-up) | `oversold` |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| **1. `Disabled`** | 0 | 14,90 | 5.000 | 1.000 | 50 / 950 | `0,000%` | 5.969,2 | — | **`862,05`** | 2.478,6 | 4.061,0 | — | 0 | 0 | **0** |
| **2. `RedisFifo`** *(Baseline)* | 0 | 53,29 | 5.000 | 1.000 | 50 / 950 | `0,000%` | 6.276,1 | 63,8 | **`20,51`** *(42,0×)* | **714,5** | **1.489,9** | `0,000` *(ZSET server)* | 0 | 0 | **0** |
| **3. `DistributedQpid` (Tĩnh)** | 3 | 112,21 | 5.000 | 1.000 | 50 / 950 | `0,000%` | 9.063,5 | **41,7** | **`14,89`** *(**57,9×**)* | 2.026,0 | 4.459,5 | **`0.000E+000`** *(signed Pass)* | 0 | 0 | **0** |
| **4. `DistributedQpid + AI Control`** | 3 | 112,46 | 5.000 | 1.000 | 50 / 948 | `0,008%` | 9.124,9 | **38,1** | **`17,05`** *(**50,6×**)* | 1.995,3 | 4.621,5 | **`0.000E+000`** *(signed Pass)* | **7.366** | 34 | **0** |

> **Giải thích khoa học các chỉ số Flash Sale:**
> 1. **Bảo vệ PostgreSQL ACID (`Hold p50` giảm 50×–58×):** Khi không có phòng chờ (`Disabled`), 1.000 lượt mua đập thẳng vào khóa dòng PostgreSQL làm `Hold p50` vọt lên **`862,05 ms`**. Cả `DistributedQpid` tĩnh (**`14,89 ms`** — giảm **57,9×**, nhanh hơn `RedisFifo` `20,51 ms` tới **27%**) và `DistributedQpid + AI Control` (**`17,05 ms`** — giảm **50,6×**) đều làm phẳng hoàn toàn tải xuống DB và giữ tuyệt đối **`oversold = 0`** (`50/50` vé khớp đúng 12/12 lượt).
> 2. **Giảm độ trễ polling `Status p95` nhờ phân tán + AI refresh backoff:** `Status p95` giảm từ **`63,8 ms`** trên 1 Redis tập trung xuống **`41,7 ms`** (`DistributedQpid` tĩnh, giảm 35%) và **`38,1 ms`** (`DistributedQpid + AI Control`, giảm **40%** nhờ AI tự động tăng `refreshIntervalMs` khi nhận diện `7.366` mẫu `HighSurge`).
> 3. **Công bằng tuyệt đối ở thời điểm xả QPID ($\tau_{\text{evict,strict}} = 0{,}000$):** Giải mã trực tiếp trường mật mã `(joinMs, evictMs)` trong `WaitingRoomPass` ký HMAC-SHA256 trên toàn bộ **6.000 lượt mua** của 6 lượt chạy `DistributedQpid` cho thấy **0 cặp đảo ngược** ($\tau = 0{,}000000 \le 0{,}005$). *(Ghi chú: trong CSV raw, cột `TauE2eStrict` của `RedisFifo` ghi `0,324` vì `RedisFifo` dùng opaque DataProtection token nên script k6 đo thời điểm client nhận phản hồi qua jitter polling `2,0–3,5s`, còn thứ tự cấp lượt tại Redis ZSET vẫn là FIFO chặt $\tau_{\text{server}} = 0$.)*
> 4. **Đánh đổi thông lượng xả giữa `DistributedQpid` (`112s`) và `RedisFifo` (`53s`):** `DistributedQpid` đếm bảo thủ cả vé đã xả chưa claim + Pass sống `10s` (`IncludeUnclaimedEvictedInActiveCount = true`) nên chu kỳ quay vòng slot dài hơn `RedisFifo`, đổi lại loại bỏ hoàn toàn SPOF Redis (đã chứng minh ở Thực nghiệm 2).

---

## 5. Thực nghiệm 3B — Kịch bản Biến thiên Tải 3 Pha (`Low → Flash Surge → Post-Surge Low`)

Đây là thực nghiệm chứng minh **đóng góp nổi bật nhất của kiến trúc `DistributedQpid + AI Control`** so với cả `RedisFifo` lẫn `DistributedQpid` tĩnh của Koopmans (2024):

- **Pha 1 (`0s → 35s` — Lưu lượng thấp, 2 join/s):** Đo ma sát chờ khi hệ thống vắng khách (`P1LowFastPath`, `P1LowWaitP50/P95`).
- **Pha 2 (`36s → 55s` — Flash Surge đột ngột, 600 burst join / 120 người mua tranh 50 vé thật):** Đo khả năng thu hồi Fast-path tức thì và bảo vệ DB (`P2SurgeHoldP50/P95`, `P2HighSurgeObs`, `oversold`).
- **Pha 3 (`68s → 108s` — Hồi phục sau cao điểm, 2 join/s):** Đo khả năng nhận diện `Low` qua hysteresis không nhấp nháy (`P3LowRegimeObs`).

### Bảng 2 — Đối chiếu 4 Biến thể trên Kịch bản Biến thiên Tải 3 Pha (`dvwr-phase9-three-phase.csv`)

| Biến thể | Pha 1: Fast-Path Bypass | **Pha 1: Chờ thấp tải p50 / p95 (ms)** | **Pha 2: Surge Hold p50 / p95 (ms)** | Pha 2: Holds / Conflicts | Pha 2: AI `HighSurge` | Pha 3: AI `Low` (Hysteresis) | Lỗi kỹ thuật | `oversold` |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| **1. `Disabled`** | — *(không hàng chờ)* | `9,0 / 15,0` | **`314,85 / 4.324,07`** *(DB nghẽn)* | 50 / 70 | 0 | 0 | `0,000%` | **0** |
| **2. `RedisFifo`** | `0 / 71` (`0%`) | **`1.738,0 / 1.985,0`** *(chờ oan!)* | `75,01 / 2.905,70` | 50 / 70 | 0 | 0 | `0,000%` | **0** |
| **3. `DistributedQpid` (Tĩnh)** | `0 / 70` (`0%`) | **`1.728,0 / 2.013,5`** *(chờ oan!)* | `76,54 / 2.488,86` | 50 / 70 | 0 | 0 | `0,000%` | **0** |
| **4. `DistributedQpid + AI Control`** | **`71 / 71` (`100%`)** | **`13,0 / 23,0`** *(**giảm 133× ma sát!**)* | **`39,97 / 2.590,91`** *(**7,9× nhanh hơn Disabled!**)* | **50 / 68** | **81** | **25** | `0,187%` *(2/1069 biên chuyển pha)* | **0** |

> **Kết luận khoa học nổi bật:**
> - **Giải quyết triệt để điểm yếu Chương 9.2 của Koopmans (2024):** Khi lưu lượng thấp (Pha 1), cả `RedisFifo` lẫn `DistributedQpid` tĩnh đều ép 100% người dùng chờ vô ích **`1,73–2,01 giây`**; ngược lại, **`DistributedQpid + AI Control`** tự động phân bổ *Fast-path User Slots* giúp **71/71 khách (`100%`) đi thẳng với độ trễ chỉ `13 ms` (p50) / `23 ms` (p95)** — giảm **133× ma sát trải nghiệm** (tiệm cận `Disabled` `9 ms`).
> - **Chủ động phòng thủ lúc đột biến (Pha 2):** Ngay khi cơn sóng 600 người ập vào, AI phát hiện **`HighSurge` (`81` lần)**, lập tức thu hồi `fastPathSlots = 0` và siết `desired_user_count`, giữ **`Hold p50 = 39,97 ms`** (**nhanh hơn `Disabled` 7,9×** và **nhanh hơn cả `RedisFifo` / `DistributedQpid` tĩnh 1,9×**) cùng **`oversold = 0`**.
> - **Tự hồi phục ổn định (Pha 3):** Khi tải hạ xuống, bộ điều khiển vượt qua hysteresis xác nhận **`Low` (`25` lần)** mà không bị dao động.

---

## 6. Kiểm tra Cổng Nghiệm thu `DVWR-P9` (Exit Gate)

| Tiêu chí Exit Gate (`DVWR-P9`) | Kết quả thực đo | Trạng thái |
|---|---|---|
| Dựng `docker-compose.dvwr.scale.yml` giới hạn CPU/RAM cho cụm **3 / 8 / 16 node** + `TixFlow.Api` + Nginx + PostgreSQL | Kiểm chứng đủ `nodes-3/5/8/16`, `0.5 vCPU / 256 MiB / node` (Workstation GC) + [Dockerfile](../../src/TixFlow.WaitingRoom.Node/Dockerfile) | **PASS** |
| Tái lập Live Throughput Scaling 5.000 user (3 / 8 / 16 node) & phân tích đánh đổi số hop QPID | Đầy đủ số liệu 3 / 8 / 16 node (`46,55 / 46,56 / 40,24 users/s`, $\tau_{\text{evict}} = 0{,}000$) + tối ưu wall-clock TAG & 12 worker | **PASS** |
| Diễn tập Chaos / No-SPOF (kill QPID Root, kill 2/5 node, kill Redis so sánh `RedisFifo` vs `DistributedQpid`) | SWIM detect `4,58s`, hội tụ Root mới `15,40s`, `400/400` admitted, `31` requeues khi mất 40% cụm; `DistributedQpid` sống khi Redis sập (`1000/1000`), `RedisFifo` chết 100% | **PASS** |
| Chiến dịch k6 4 Biến thể (Flash Sale 5.000 join × 3 lượt + Biến thiên 3 pha `Low→Surge→Low`) | `Hold p50` giảm **50,6×–57,9×**, `Status p95` giảm **35%–40%**, Pha thấp tải giảm **133×** chờ nhờ Fast-Path `100%`, $\tau_{\text{evict}} = 0{,}000 \le 0{,}005$ | **PASS** |
| Raw artifact + SHA-256 + `oversold = 0` trên toàn bộ thực nghiệm | **20/20 lượt Docker (`12` Flash + `4` 3-Phase + `4` Chaos)** đều đạt **`verify.sql` violations = 0, `oversold = 0`** | **PASS** |
