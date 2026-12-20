# Lộ trình Xây dựng Distributed Virtual Waiting Room (DVWR) cho TixFlow theo mô hình QPID + SWIM + TAG

- **Ngày ban hành:** 17/12/2026
- **Tài liệu nền tảng:** Josja Koopmans (2024), *"Distributed Virtual Waiting Room"*, Bachelor's Thesis in Computing Science, Radboud University (28/07/2024).
- **Mục tiêu định hướng mới:** Nâng cấp/chuyển hướng phân hệ Virtual Waiting Room của **TixFlow** từ mô hình hàng đợi tập trung trên một cụm Redis đơn lẻ (*Centralized Redis Lua FIFO*) sang **Phòng chờ ảo Phân tán không điểm lỗi đơn (*No-SPOF Distributed Virtual Waiting Room — DVWR*)** dựa trên **QPID + SWIM + TAG**, vẫn gắn kết chặt chẽ với lõi giao dịch đặt vé PostgreSQL ACID (`oversold = 0`), Keycloak OIDC, RabbitMQ Worker và giao diện Next.js hiện có.
- **Chiến lược kế thừa (Dual-Engine):** Giữ nguyên cài đặt **Redis Lua FIFO** đã hoàn thành (`WaitingRoom:Engine = RedisFifo`) làm **nhánh đối chứng cơ sở (*Baseline Comparator*)** và xây dựng nhánh mới **`WaitingRoom:Engine = DistributedQpid`** làm kiến trúc mục tiêu chính. Nhờ đó, TixFlow có thể thực nghiệm so sánh định lượng **3 chế độ** trên cùng một nền tảng: `(1) Disabled` vs `(2) Centralized Redis FIFO` vs `(3) Distributed QPID + SWIM + TAG`.

---

## 1. Tổng quan Chuyển dịch Kiến trúc

### 1.1. Kiến trúc 4 thành phần (theo Koopmans 2024, Mục 4.1) tích hợp vào TixFlow

```text
[Users (Browser / k6)]
        │  HTTPS (Join / CheckIn / Leave / Hold)
        ▼
┌───────────────────────────────────────────────────────────────────────────┐
│  INTERFACE LAYER (TixFlow Frontend Next.js + TixFlow.Api Router/Gateway)  │
│  - Next.js Waiting Room UI (lưu Ticket ký mật mã, vị trí đơn điệu, ETA)   │
│  - Sticky Router theo ticket.node_id + tự động failover sang node ngẫu    │
│    nhiên khi node cũ sập (re-queue minh bạch theo join_time đã ký)        │
│  - Hold Gate tại POST /api/v1/holds & AI /confirm-hold (xác minh Pass)    │
└───────────────┬──────────────────────────────────────────┬────────────────┘
                │ Inter-cluster HTTP / gRPC                │ ACID Booking
                ▼                                          ▼
┌─────────────────────────────────────────┐   ┌─────────────────────────────┐
│  WAITING ROOM CLUSTER (N >= 1 Nodes)    │   │  TIXFLOW CORE WEBSITE/API   │
│  TixFlow.WaitingRoom.Node (.NET 8)      │   │  - Booking / Hold (10m TTL) │
│  - In-memory Local Priority Queue       │   │  - PostgreSQL 16 (oversold  │
│  - QPID Rooted Spanning Tree + Weight   │   │    = 0, Idempotency Ledger) │
│    Table + Lazy Update / findRoot       │   │  - Orders / Mock Payment    │
│  - TAG Tree Aggregation & Root Eviction │   │  - RabbitMQ Outbox/Inbox    │
│  - Simplified SWIM (Round-Robin Ping)   │   │  - QR Tickets & Check-in    │
│  - Dynamic Spanning Tree Membership     │   │  - AI Assistant (4 Tools)   │
└─────────────────────────────────────────┘   └─────────────────────────────┘
```

### 1.2. Bảng đối chiếu chuyển đổi từ Kiến trúc cũ sang Kiến trúc DVWR mới

| Khía cạnh | Kiến trúc cũ (`RedisFifo` — giữ làm Baseline) | Kiến trúc mới (`DistributedQpid` — Mục tiêu chính) |
|---|---|---|
| **Cấu trúc hàng đợi** | 1 Redis Sorted Set dùng chung (`INCR` + Lua) | **QPID** phân tán trên cây khung có gốc (*rooted spanning tree*); mỗi node giữ local priority queue trong RAM (*item locality*, không giới hạn bởi RAM 1 node) |
| **Điểm lỗi đơn (SPOF)** | Redis là điểm điều phối tập trung (lỗi Redis → fail-closed `503`) | **Không có SPOF** ở tầng hàng chờ: bất kỳ node nào sập (miễn còn $\ge 1$ node sống), SWIM phát hiện, cây khung tự nối lại và client tự re-queue giữ nguyên vị trí bằng `Ticket` đã ký |
| **Trọng số & Thứ tự công bằng** | `sequence` tăng đơn điệu trên Redis ($\tau_{\text{server}} = 0$) | Bộ ba **`(join_time, ticket_id, node_id)`**; Relaxed FIFO với mục tiêu **Normalized Kendall-Tau $\tau \le 0{,}005$** |
| **Định danh & Bảo mật phiên** | `queueId` trên Redis + `AdmissionToken` (DataProtection) | **`Ticket`** (khi chờ) & **`Pass`** (khi đã xả) ký mật mã (HMAC-SHA256 / Ed25519 dùng khóa chung của cụm); client gửi lại `Ticket` mỗi nhịp `CheckIn` và nhận `Ticket` mới |
| **Cơ chế xả hàng (Eviction)** | `WaitingRoomController` trên các API replica chạy Lua `GrantNext` theo ngân sách Redis | **TAG Tree Aggregation** kích hoạt đồng thời theo chu kỳ, chỉ chạy tại **QPID Root** (0 hoặc 1 root); đếm tổng `(active_passes, waiting_tickets)` và gọi `deleteMin` đúng `min(waiting, desired - active)` lần |
| **Phát hiện lỗi & Scale cụm** | API replica stateless, phụ thuộc Redis cố định | **Simplified SWIM** (Round-Robin Probe Target Selection, direct broadcast) + **Dynamic Spanning Tree Membership** thêm/xóa node trực tuyến không cần dừng hàng chờ |
| **Kiểm chứng hệ thống** | Testcontainers + k6 trên 3 API replica | 2 tầng chuẩn học thuật: **(1) Deterministic Simulation Testing (DST)** 1ms-tick trên 27 tổ hợp × 1.000 lượt lặp + **(2) Live Multi-Node Testing** (3 / 8 / 16 node) + **3-way k6 Benchmark** |
| **Tích hợp đặc thù TixFlow** | Gắn chặt `eventSessionId`, Hold TTL 10 phút, Adaptive Phase 08 & AI Phase 09A | **Kế thừa & nâng tầm:** phân vùng cụm theo `eventSessionId`, ánh xạ `Pass` sang Hold Gate + `Idempotency-Key`, giữ Hold TTL cố định 10 phút, và tích hợp **Bộ điều tiết lưu lượng kiểm soát bằng AI** tự động nhận diện chế độ **Lưu lượng cao / Lưu lượng thấp** để đóng/mở *Fast-path User Slots*, co giãn `desired_user_count` của TAG và điều chỉnh nhịp `next_refresh_time` |

---

## 1.3. Ý nghĩa và Chức năng Điều tiết Lưu lượng được Kiểm soát bằng AI (Phát hiện Lưu lượng Cao / Thấp)

Trong thiết kế gốc của Koopmans (2024), có **hai hạn chế lớn** khi đưa vào hệ thống bán vé thực tế:
1. Tham số `desired_user_count` (số người được phép vào site) là **hằng số tĩnh cài từ lúc khởi động** (Mục 4.5, trang 19), không tự co giãn theo sức khỏe thực tế của backend/DB.
2. Hệ thống **ép 100% người dùng vào phòng chờ kể cả khi lưu lượng rất thấp** (Mục 7.1.1 & Mục 9.2, trang 43), tạo ma sát trải nghiệm không cần thiết (*unnecessary user friction*) vì bài toán quyết định *khi nào bật/tắt hàng chờ* (*không quá sớm gây phiền, không quá muộn gây sập site*) rất khó giải bằng ngưỡng tĩnh.

TixFlow khắc phục đồng thời cả hai điểm nghẽn này bằng **Lớp Điều tiết Lưu lượng Kiểm soát bằng AI (*AI-Controlled Traffic Regulation*)** kết hợp dữ liệu dự báo chuỗi thời gian (1 / 5 / 15 phút) với tín hiệu sức khỏe tức thời (Hold p95/p99, 429/5xx, DB probe, RabbitMQ outbox lag):

### A. Ý nghĩa thực tiễn & học thuật
1. **Chủ động phòng ngừa (*Proactive*) thay vì phản ứng muộn (*Reactive*):** Bộ điều khiển ngưỡng tĩnh chỉ bóp lượt *sau khi* độ trễ DB đã tăng vọt hoặc lỗi 5xx đã xảy ra — khi đó cơn sóng đầu của flash sale đã kịp gây nghẽn connection pool và khóa dòng PostgreSQL. AI phát hiện sớm xu hướng tăng tốc lưu lượng (tốc độ `join/s`, `status RPS`, `queue growth rate`, lịch sắp mở bán) để siết phòng thủ **trước khi** tải chạm điểm gãy.
2. **Tối ưu kép giữa *Bảo vệ hệ thống* (khi tải cao) và *Trải nghiệm mượt mà* (khi tải thấp):** Tránh hai cực đoan phổ biến của phòng chờ tĩnh — hoặc mở quá rộng gây sập DB lúc cao điểm, hoặc đóng quá chặt/bắt xếp hàng oan lúc thấp điểm làm tăng tỷ lệ khách bỏ mua (*abandonment rate*).
3. **An toàn có biên (*Deterministically Bounded AI*) — không hy sinh tính đúng:** AI **không bao giờ** tự ý thao tác trực tiếp vào QPID, không tự tăng vượt ngưỡng an toàn cứng của hệ thống, không phá vỡ công bằng FIFO ($\tau \le 0{,}005$) và không can thiệp bất biến `oversold = 0` trên PostgreSQL.

### B. Cơ chế điều chỉnh hai chiều theo Trạng thái Lưu lượng

| Trạng thái AI phát hiện / dự báo | Dấu hiệu đầu vào | Hành động điều chỉnh lên cụm DVWR (QPID + TAG) | Tác dụng thực tế |
|---|---|---|---|
| **1. Lưu lượng CAO / Sắp đột biến** (*High-Traffic / Predicted Surge*) | Dự báo `predictedJoinsPerSecond` / `predictedHoldRps` (1–5 phút) vượt ngưỡng cảnh báo trong 2 cửa sổ liên tiếp, hoặc hàng chờ tăng nhanh, hoặc sắp tới giờ mở bán cao điểm | - **Tắt ngay `fastPathSlots` (`= 0`):** Kích hoạt xếp hàng QPID chủ động *trước khi* bão request chạm Booking API.<br>- **Co hẹp chủ động `desired_user_count` / tốc độ xả TAG:** Hạ dần trong biên an toàn (ví dụ giảm tối đa 20% ở `BoundedAuto`, hoặc về mức bảo vệ khi DB suy giảm) để làm phẳng đỉnh tải (*peak shaving*).<br>- **Giãn nhịp `next_refresh_time`:** Tăng nhẹ chu kỳ `CheckIn` (kèm jitter) để chặn bão polling (*polling storm*) trên các node DVWR.<br>- **Phát cảnh báo vận hành sớm:** Gợi ý scale thêm node DVWR (thêm node trực tuyến qua Dynamic Spanning Tree Membership). | Ngăn sập DB/lock contention, giữ Hold p95/p99 ổn định, bảo vệ toàn bộ người đang ở bước checkout/payment. |
| **2. Lưu lượng BÌNH THƯỜNG** (*Steady / Normal Queue*) | Tải thực đo và dự báo nằm trong vùng ổn định; hệ thống `Healthy` | - Duy trì `desired_user_count` và `evict_rate` ở mức tối ưu theo sức chịu tải thực tế của Booking API.<br>- Giữ nhịp `CheckIn` chuẩn và cập nhật ETA ổn định. | Tối đa hóa thông lượng bán vé trong khi vẫn giữ $\tau \le 0{,}005$ và không gây dao động (*oscillation*). |
| **3. Lưu lượng THẤP / Đang rút sau cao điểm** (*Low-Traffic / Post-Surge Recovery*) | Dự báo 1–15 phút duy trì dưới ngưỡng thấp ổn định, không có dấu hiệu đợt sóng mới **VÀ** hệ thống xác nhận `Healthy` liên tiếp qua ngưỡng *hysteresis* | - **Giai đoạn đang còn người chờ (xả nhanh có kiểm soát):** Nâng dần `desired_user_count` / tốc độ xả TAG từng bước nhỏ (tối đa +10%/cửa sổ sau 3 cửa sổ `Healthy`) để nhanh chóng xả cạn hàng chờ.<br>- **Giai đoạn hàng chờ đã rỗng:** Cấp phát **`fastPathSlots > 0`** về các node DVWR → khách mới nhận ngay `Pass` đi thẳng vào mua vé (*frictionless bypass*, giải quyết Koopmans Mục 9.2).<br>- **Tối ưu tài nguyên:** Báo trạng thái an toàn để thu gọn bớt node dư thừa qua Dynamic Membership. | Xóa bỏ ma sát chờ vô ích lúc vắng khách, giảm mạnh thời gian chờ sau đỉnh bán vé và tối ưu chi phí hạ tầng. |

### C. Hàng rào an toàn bắt buộc (*Safety Guardrails*)
- **Công thức giới hạn cứng:**
  $$\text{effectiveTarget} = \min\!\big(\text{clamp}(\text{AI\_Target},\, C_{\min},\, C_{\max}),\; \text{deterministicSafeTarget}\big)$$
- **Quy tắc nhường quyền ưu tiên:** Tín hiệu sức khỏe tức thời (`Stopped` / `Degraded` từ Hold p95, 5xx, DB probe, Worker/outbox) luôn có quyền phủ quyết AI; nếu model AI lỗi, timeout, `confidence`/`dataQuality` thấp hoặc dự báo quá hạn (`Stale`), cụm tự động **fallback** tức thì về bộ điều khiển thích ứng xác định.
- **Lộ trình bật an toàn 3 cấp:** `Shadow` (chỉ dự báo, ghi log & đánh giá MAE/WAPE) → `Advisory` (đề xuất cho Operator/Admin duyệt kèm `reasonCodes`) → `BoundedAuto` (tự động điều chỉnh trong biên khóa cứng trên danh sách canary, có kill switch tức thì; mặc định tắt cho tới khi qua đối chứng thực nghiệm ở `DVWR-P9`).

---

## 2. Giả định Môi trường & 3 Ràng buộc Hình thức (Khóa trước khi code)

Theo Koopmans (2024, Mục 2.2 & 2.3):

1. **3 Ràng buộc chất lượng bắt buộc:**
   - **Ràng buộc 1 (Fairness):** Khoảng cách Kendall-Tau chuẩn hóa giữa thứ tự `Join` và thứ tự `Evicted/Leave` phải tiệm cận $0$, đạt ngưỡng **$\tau \le 0{,}005$** ngay cả khi có node thêm/xóa động.
   - **Ràng buộc 2 (Active Capacity):** Số người dùng đang truy cập vào luồng mua vé (`on_site / active passes`) bám sát `desired_user_count` (`maxConcurrentAdmissions`) — có thể dao động biên nhẹ trong cửa sổ giữa hai nhịp TAG nhưng không vượt quá lớn và luôn xả thêm ngay khi còn chỗ trống.
   - **Ràng buộc 3 (No-SPOF & Inventory Safety):** Bất kỳ node Waiting Room nào dừng đột ngột cũng không làm gián đoạn hàng chờ (khi còn $\ge 1$ node sống); đồng thời tầng PostgreSQL giữ tuyệt đối bất biến **`oversold = 0`** trong mọi kịch bản.
2. **Giả định môi trường (ghi minh bạch trong đặc tả và báo cáo):**
   - *Mạng:* Không xử lý phân mảnh mạng (*network partitions*) ở phạm vi lõi QPID/SWIM; gói tin gửi tới node chưa chết sẽ đến trong thời gian hữu hạn (không yêu cầu kênh truyền đảm bảo FIFO vì đã có *FIFO workaround*).
   - *Mô hình lỗi:* *Crash-stop* hoàn toàn (node hoặc chạy bình thường hoặc dừng hẳn), tần suất sự cố tương đối hiếm.
   - *Đồng hồ:* Đồng hồ giữa các node Waiting Room đồng bộ (qua NTP/chrony) và tăng đơn điệu.

---

## 3. Kế hoạch Chia Giai đoạn Chi tiết (DVWR Phase 1 → Phase 10)

Mỗi phase được thiết kế nhỏ gọn, độc lập kiểm chứng và có **Cổng nghiệm thu (Exit Gate)** rõ ràng trước khi chuyển bước. *(Lưu ý: `DVWR-P8` có thể chạy sớm/song song để lấy bộ số liệu chuẩn tham chiếu bằng Rust từ `zegevlier/waitingroom` rồi đối chiếu lại sau `DVWR-P6/P7`.)*

| Mã Phase | Tên giai đoạn | Phạm vi đối chiếu Koopmans (2024) & TixFlow | Dự án / Module chạm tới | Điều kiện đóng Phase (Exit Gate) |
|---|---|---|---|---|
| **DVWR-P1** | Đặc tả lõi, Khung xác định & `Ticket`/`Pass` mật mã | Ch. 2, Mục 4.1–4.2, Phụ lục A.1 | `src/TixFlow.WaitingRoom.Core` *(mới)* | Unit test pass 100% cho `QueueWeight`, ký/xác minh/chống giả mạo `Ticket` & `Pass`, hợp đồng giao thức |
| **DVWR-P2** | Lõi Hàng đợi Ưu tiên Phân tán **QPID** (có tối ưu & Non-FIFO) | Ch. 3, Mục 4.3, 4.4 | `TixFlow.WaitingRoom.Core/Qpid` | Hand-made tests pass: $\le 1$ root, bất biến QPID (Eq. 1), bỏ return `deleteMin`, bộ đếm non-FIFO |
| **DVWR-P3** | Cơ chế Xả hàng Phân tán bằng **TAG Aggregation** | Mục 4.5, 5.2 | `TixFlow.WaitingRoom.Core/Eviction` | Test xác minh chỉ Root chạy TAG, đếm cộng dồn đúng khi 2 aggregation chồng lấn, xả đúng `min(queue, desired - active)`, dọn hết hạn |
| **DVWR-P4** | Phát hiện lỗi **SWIM** rút gọn & **Dynamic Spanning Tree Membership** | Mục 4.6, 4.7, 5.1 | `TixFlow.WaitingRoom.Core/Membership` | Test xác minh 3 bất biến Membership khi thêm/xóa node, tái tạo cây xác định khi xung đột cùng `iteration_number` |
| **DVWR-P5** | **Deterministic Simulation Testing (DST)** & Đo **Kendall-Tau** | Mục 6.1, 9.4, Phụ lục A.2 | `tests/TixFlow.WaitingRoom.SimTests` *(mới)* | Chạy đạt 27 tổ hợp (100/500/2.500 user × 0/1/5 node churn × Target 20/100/INF), $\tau \le 0{,}005$, 0 lỗi bất biến + kịch bản dropout/interlacing |
| **DVWR-P6** | **Node Runtime HTTP**, **Interface Router** & Tích hợp TixFlow | Mục 4.1, 4.2 + TixFlow Booking/UI | `src/TixFlow.WaitingRoom.Node` *(mới)*, `TixFlow.Api`, `tixflow-frontend` | Cụm 3 node sống chạy cùng `TixFlow.Api` + PostgreSQL: sticky routing, kill 1 node giữa chừng client tự re-queue đúng thứ tự, Hold Gate & `oversold=0` |
| **DVWR-P7** | Cải tiến Production (**Future Work Ch. 9** + **Điều tiết lưu lượng bằng AI cao/thấp**) | Mục 9.1, 9.2 + Phase 08/09A (`ai-predictive-admission-spec.md`) | `Core`, `Node`, `TixFlow.Api`, `tixflow-frontend` | (7A) Ước lượng vị trí & ETA qua TAG; (7B) Fast-path User Slots khi tải thấp; (7C) Bộ điều khiển AI phân biệt **lưu lượng cao / thấp** điều chỉnh `fastPathSlots`, `desired_user_count` & `next_refresh_time` theo `Shadow → Advisory → BoundedAuto` có fallback an toàn |
| **DVWR-P8** | **Benchmark Nhanh & Kiểm chứng Số liệu bằng Rust** (`zegevlier/waitingroom`) | Ch. 6 (`github.com/zegevlier/waitingroom`), Bảng 6.1, 6.2 & Phụ lục A.2 | `benchmarks/rust-waitingroom/` *(mới)*, `docs/reports/dvwr-rust-benchmark.md` | Tái lập nhanh bằng Rust `cargo --release`: 27 tổ hợp × 1.000 lượt DST ($\tau \le 0{,}005$) + Live 3/8/16 node (5.000 user, 500 concurrent); chạy Rust load harness đối chiếu chéo số liệu với TixFlow DVWR |
| **DVWR-P9** | **Live Multi-Node TixFlow (3/8/16 node)** & **Đối chứng 4 Biến thể k6** | Mục 6.2 + TixFlow Phase 09/10 + AI Cao/Thấp | `docker-compose.dvwr*.yml`, `load/`, `scripts/` | Đo tải 5.000 user trên 3/8/16 node TixFlow; diễn tập chaos kill node/Root; báo cáo đối chứng `Disabled` vs `RedisFifo` vs `DistributedQpid` tĩnh vs `DistributedQpid + AI Control` |
| **DVWR-P10** | **Nghiệm thu E2E, Live AI, Triển khai VPS & Bàn giao KLTN** | TixFlow Phase 04/05, 10, 11, 12 | Toàn stack + `docs/release/` | Đóng E2E browser, chấm 20 case AI thật, deploy cụm DVWR + TixFlow lên VPS HTTPS, diễn tập restore, video demo 8–12 phút & báo cáo 6 chương |

---

## 4. Đặc tả Chi tiết Từng Phase

### DVWR-P1 — Đặc tả Lõi, Abstraction Xác định & Cấu trúc `Ticket` / `Pass`
- **Mục tiêu:** Tạo thư viện lõi **`TixFlow.WaitingRoom.Core`** hoàn toàn thuần túy (*pure deterministic core*), không gọi trực tiếp `DateTime.UtcNow`, `Random.Shared` hay `HttpClient` để cùng một mã nguồn vừa chạy được trên **Deterministic Simulation (DVWR-P5)** vừa chạy được trên **HTTP Node thật (DVWR-P6)**.
- **Đầu việc chi tiết:**
  1. Định nghĩa các abstraction xác định: `ISimulationClock` (mili-giây đơn điệu), `IDeterministicRandom`, `INodeMessageBus` / `INodeTransport`, `NodeId`, `EventSessionId`.
  2. Định nghĩa khóa trọng số hàng đợi **`QueueWeight(long JoinTimeMs, Guid TicketId, NodeId NodeId)`** so sánh theo thứ tự từ điển (1. `JoinTimeMs` nhỏ hơn ưu tiên trước → 2. `TicketId` ngẫu nhiên phân định hòa đồng nhất → 3. `NodeId` đảm bảo re-join không trùng bản ghi trong QPID).
  3. Định nghĩa cấu trúc **`Ticket`** (đối chiếu Phụ lục A.1.1 + ngữ cảnh TixFlow):
     - `Identifier (Guid)`, `EventSessionId (Guid)`, `Subject (string)`, `JoinTimeMs (long)`, `NextRefreshTimeMs (long)`, `ExpiryTimeMs (long)`, `NodeId`, `PreviousPositionEstimate (int?)`, `EvictionTimeMs (long?)`.
  4. Định nghĩa cấu trúc **`Pass`** (đối chiếu Phụ lục A.1.2 + ngữ cảnh TixFlow):
     - `Identifier (Guid)`, `EventSessionId (Guid)`, `Subject (string)`, `NodeId`, `QueueJoinTimeMs (long)`, `PassCreationTimeMs (long)`, `ExpiryTimeMs (long)`, `EvictionTimeMs (long)`.
  5. Cài đặt lớp ký và xác minh mật mã `ITokenSigner` (HMAC-SHA256 / Ed25519 với key rotation ID) để mọi node trong cụm đều xác minh được `Ticket`/`Pass` do node khác cấp mà không cần hỏi DB hay Redis.
- **Tiêu chí nghiệm thu:** Build sạch; unit test kiểm tra 100% tính toàn vẹn chữ ký, từ chối sửa đổi trường (`join_time`, `subject`, `event_session_id`), từ chối hết hạn, và thứ tự toàn phần của `QueueWeight`.
- **Trạng thái (17/12/2026): DONE** — Đã tạo `src/TixFlow.WaitingRoom.Core` (0 warning dưới `TreatWarningsAsErrors`), cài đặt `NodeId`/`TicketIdentifier`/`EventSessionKey`, `ISimulationClock`/`ManualSimulationClock`/`SystemSimulationClock`, `SeededRandom` (SplitMix64), `INodeTransport`, `QueueWeight`, `WaitingRoomTicket`/`WaitingRoomPass`, hợp đồng `Join`/`CheckIn`/`Leave` và `HmacTokenSigner` (HMAC-SHA256 + domain separation + key rotation + constant-time verify). Kiểm thử `DvwrPrimitivesAndWeightTests` + `DvwrTokenSignerTests` đạt **20/20 passed**.

---

### DVWR-P2 — Lõi Hàng đợi Ưu tiên Phân tán QPID (Modified QPID)
- **Mục tiêu:** Hiện thực thuật toán **QPID** (Bajpai et al., 2008) kèm toàn bộ cải tiến trong Koopmans (2024, Mục 3.3, 4.3, 4.4).
- **Đầu việc chi tiết:**
  1. **Local Priority Queue:** Mỗi node quản lý hàng đợi ưu tiên cục bộ (Min-Heap / SortedSet theo `QueueWeight`) + bảng tra cứu nhanh theo `Ticket.Identifier` để phục vụ `CheckIn`, `Abandon` và dọn hết hạn. Phần tử **không bao giờ di chuyển** sang node khác trừ khi node chết và client re-queue.
  2. **Trạng thái QPID tại mỗi node:**
     - `ParentNodeId` (`NodeId?` — trỏ về chính nó nếu là Root, trỏ tới 1 hàng xóm trên cây khung, hoặc `null` trong lúc chuyển trạng thái).
     - `WeightTable`: bảng `Dictionary<NodeId, QueueWeight?>` gồm entry của chính node (trọng số nhỏ nhất trong local queue, `null` nếu rỗng) và của từng hàng xóm trực tiếp trên cây khung (trọng số nhỏ nhất của nhánh đó).
     - `LastSentWeights`: theo dõi trọng số gần nhất đã gửi cho từng hàng xóm để hỗ trợ *lazy updating*.
  3. **Các phép toán QPID & Cải tiến Koopmans (Mục 4.3):**
     - `Insert(ticket)`: chèn vào local queue; nếu phần tử đầu local queue thay đổi, kích hoạt `Update`.
     - `DeleteMin()`: nếu không phải Root thì chuyển tiếp lên `Parent`; tại Root, lấy phần tử nhỏ nhất ra khỏi local queue, chuyển sang danh sách `EvictedTickets`, sau đó kích hoạt `FindRoot` để căn chỉnh lại con trỏ. **Bỏ thông điệp trả về** cho node khởi phát `DeleteMin` (Mục 4.3.1).
     - `Update(from, weight, seq)` & `FindRoot(from, weight, seq, timestamp)`: cập nhật bảng trọng số và tái định tuyến Root.
     - **Non-FIFO Channel Workaround (Mục 4.3.2):** Mỗi node giữ `OutgoingSeq[peerId]` và `IncomingSeq[peerId]`; mỗi khi gửi `Update` hoặc `FindRoot`, tăng bộ đếm và đính kèm; bên nhận bỏ qua mọi thông điệp có `seq < IncomingSeq[sender]`.
  4. **Khởi tạo mạng (Mục 4.4):** Node khởi đầu tự đặt trọng số ban đầu và `Parent = self`; các node tham gia sau đi qua quy trình Membership Change ở DVWR-P4.
- **Tiêu chí nghiệm thu:** Bộ test thủ công (*hand-made tests*) xác minh trên mạng 1, 3, 5, 8 node: đúng thứ tự ưu tiên toàn cục, luôn có tối đa 1 Root, giữ đúng bất biến bảng trọng số QPID (Eq. 1), và không hỏng trạng thái khi cố tình đảo ngược thứ tự gửi thông điệp `Update`/`FindRoot`.
- **Trạng thái (17/12/2026): DONE** — Đã cài đặt `LocalTicketQueue`, `QpidMessages` (bỏ return message của `DeleteMin`), `PeerSequenceTracker` (bộ đếm đơn điệu kênh non-FIFO), `QpidWeightTable` (lazy updating theo nhánh), `QpidNodeEngine` (có buffer chống ping-pong khi `DeleteMin` vượt `FindRoot` trên kênh non-FIFO) và `QpidInvariantChecker` (kiểm tra $\le 1$ root & Eq. 1). Kiểm thử `DvwrQpidComponentsTests` + `DvwrQpidProtocolTests` (gồm mạng 1/3/5/8 node và đảo thứ tự gói tin LIFO/ngẫu nhiên) đạt **10/10 passed** (tổng suite DVWR **30/30 passed** trên bản Release, 0 warning).

---

### DVWR-P3 — Xả hàng Phân tán bằng TAG Aggregation
- **Mục tiêu:** Hiện thực cơ chế đếm tổng số người dùng toàn cụm và xả hàng tự động không cần điều phối viên tập trung (Koopmans Mục 4.5 & 5.2).
- **Đầu việc chi tiết:**
  1. **Kích hoạt đồng bộ (Mục 4.5.1):** Bộ định thời (*Eviction Timer*, mặc định cấu hình 1s) chạy đồng thời trên mọi node. Chỉ node đang là **QPID Root** mới khởi phát phép cộng dồn TAG; nếu tại thời điểm kích hoạt không có Root (do đang xử lý eviction trước đó hoặc đang chuyển cây), an toàn bỏ qua chu kỳ đó.
  2. **Giao thức TAG Aggregation (Mục 4.5.2):**
     - Gắn `AggregationIteration = currentTimestampMs` tăng đơn điệu.
     - Root gửi `AggregateRequest(iteration)` tới mọi hàng xóm trên cây khung; mỗi node trung gian chuyển tiếp tới các hàng xóm khác (trừ node gửi tới).
     - Node lá phản hồi `AggregateResponse(iteration, activePassCount, waitingQueueCount)`.
     - Node cha sau khi nhận đủ phản hồi từ các nhánh con thì cộng thêm số liệu cục bộ của mình và gửi ngược lên cha.
     - **Xử lý chồng lấn (Mục 5.2):** Nếu một node nhận `AggregateRequest` có `iteration` lớn hơn, hủy bỏ trạng thái thu gom của `iteration` cũ; mọi request/response có `iteration` nhỏ hơn bị bỏ qua.
  3. **Thực thi Eviction & Dọn dẹp định kỳ (Mục 4.5.3):**
     - Khi Root nhận đủ tổng toàn mạng `(totalActiveOnSite, totalInQueue)`, tính:
       `evictCount = Math.Min(totalInQueue, Math.Max(0, desiredUserCount - totalActiveOnSite))`
     - Gọi `QPID.DeleteMin()` đúng `evictCount` lần.
     - Cơ chế dọn dẹp định kỳ (*Cleanup Timer*): loại bỏ `Waiting` ticket quá `expiry_time` (user đóng trình duyệt ngừng `CheckIn`), `Evicted` ticket quá hạn không gọi `Leave`, và `Pass` quá hạn trên site.
- **Tiêu chí nghiệm thu:** Test xác minh: (a) chỉ Root phát TAG; (b) 2 vòng TAG chạy song song chỉ giữ kết quả của vòng mới hơn; (c) khi 1 node sập giữa vòng TAG thì vòng đó không treo hệ thống mà vòng sau hoàn tất bình thường sau recovery; (d) `totalActiveOnSite` bám sát `desiredUserCount`.
- **Trạng thái (17/12/2026): DONE** — Đã cài đặt `ActivePassRegistry`, `TagMessages` (`TagAggregateCounts`, `TagAggregateRequestMessage`, `TagAggregateResponseMessage`), `TagEvictionEngine` (trigger đồng bộ chỉ chạy tại QPID Root, xử lý chồng lấn theo `iteration`, xả `min(queue, desired - active)` kèm tùy chọn tính vé đã xả chưa claim, cập nhật động `DesiredUserCount` và `RunCleanup`), đồng thời gia cố `QpidDeleteMinMessage.RequiredSequence` chống nhầm burst nối tiếp với non-FIFO overtake. Kiểm thử `DvwrTagEvictionTests` đạt **7/7 passed** (tổng **37/37 DVWR tests / 70/70 Release tests pass**, 0 warning).

---

### DVWR-P4 — Phát hiện lỗi SWIM rút gọn & Thay đổi Thành viên Cây khung Động
- **Mục tiêu:** Đảm bảo tính **No-SPOF** và khả năng thêm/xóa node trực tuyến (*horizontal scaling*) mà không dừng hàng chờ (Koopmans Mục 4.6, 4.7, 5.1).
- **Đầu việc chi tiết:**
  1. **Simplified SWIM Fault Detector (Mục 4.6 & 4.6.1):**
     - Mỗi node giữ danh sách đầy đủ các thành viên cụm (`MembershipList`).
     - Thực hiện **Round-Robin Probe Target Selection** theo chu kỳ (`FaultDetectionPeriod`, ví dụ 500ms): xáo trộn vòng lặp và ping lần lượt từng node khác với `FaultDetectionTimeout` (ví dụ 200ms) để đảm bảo thời gian phát hiện lỗi có cận trên xác định.
     - Không dùng indirect probe, không dùng suspicion mechanism và không dùng infection dissemination (broadcast trực tiếp sự kiện thay đổi thành viên để rút ngắn thời gian tạm dừng hàng chờ).
  2. **Cập nhật Cây khung Xác định (Mục 4.7.1):**
     - Mỗi cây khung đi kèm `SpanningTreeIterationNumber` (tăng 1 mỗi lần đổi).
     - Thêm node: thêm đỉnh mới không có cạnh; Xóa node: bỏ đỉnh và mọi cạnh liên thuộc.
     - Vòng lặp nối thành phần liên thông (*connected components*): chọn 2 thành phần theo heuristic xác định (ưu tiên cân bằng bậc cây và tối thiểu số cạnh thay đổi) rồi nối 1 cạnh giữa 2 đỉnh đại diện cho tới khi chỉ còn 1 thành phần liên thông duy nhất.
     - Broadcast `(newTree, iterationNumber, addedOrRemovedNodeId)` tới mọi node còn lại.
  3. **Áp dụng Cây khung & Chọn lại QPID Parent (Mục 4.7.2 & 4.7.3):**
     - Bỏ qua cây có `iterationNumber` cũ hơn.
     - Tính tập cạnh bị xóa và cạnh được thêm so với cây hiện tại.
     - Với cạnh bị xóa: xóa khỏi `WeightTable`, hủy `Parent = null`, bật cờ `NeedsFindRoot = true`.
     - Với cạnh được thêm: đăng ký hàng xóm mới vào `WeightTable` (chưa có giá trị cho tới khi nhận `Update`).
     - Gửi `Update` tới mọi hàng xóm chưa có giá trị mới nhất.
     - Chỉ chọn lại `Parent` khi đã có đủ trọng số của mọi hàng xóm trong `WeightTable`:
       - Nếu có ít nhất 1 trọng số khác rỗng → chọn hàng xóm có trọng số nhỏ nhất (hoặc chính mình).
       - Nếu toàn bộ rỗng (hàng chờ trống) → chọn hàng xóm nằm trên đường đi ngắn nhất tới node có **`NodeId` nhỏ nhất trong cụm** để bảo chứng duy nhất 1 Root.
     - Sau khi chốt `Parent`, nếu `NeedsFindRoot == true` thì kích hoạt `FindRoot` và gửi vòng `Update` đồng bộ cuối.
  4. **Xử lý Xung đột Đồng thời (Mục 4.7.4):**
     - Khi 2 node đồng thời khởi phát thay đổi thành viên với cùng `iterationNumber` (tạo 2 cây khác nhau ở cùng phiên bản): node phát hiện xung đột **tái tạo toàn bộ cây khung từ đầu** bằng cách sắp xếp danh sách thành viên tăng dần theo `NodeId` và thêm lần lượt vào cây rỗng theo thuật toán xác định, tăng phiên bản rồi broadcast lại. Nhờ tính xác định, mọi node hội tụ về đúng một cây duy nhất.
- **Tiêu chí nghiệm thu:** Kiểm chứng đầy đủ 3 bất biến của Mục 5.1: (1) đồ thị luôn là 1 cây khung liên thông không chu trình, (2) tối đa 1 QPID Root sau hội tụ, (3) mọi node còn sống hội tụ cùng danh sách thành viên & cây khung trong các kịch bản: join tuần tự, join đồng thời, crash 1 node, crash Root, và crash + join đồng thời gây xung đột `iterationNumber`.
- **Trạng thái (17/12/2026): DONE** — Đã cài đặt `SpanningTree` (nối thành phần xác định ưu tiên cân bằng bậc, `ReconstructFromScratch`, `GetNextHopToward`, `IsValidSpanningTree`), `SwimFaultDetector` (Round-Robin probing + timeout không suspicion), `MembershipEngine` (stashing early updates, bầu lại QPID parent, tái tạo xác định khi xung đột cùng `IterationNumber`) và `MembershipInvariantChecker`. Kiểm thử đạt **11/11 SWIM/Membership passed** (tổng **48/48 DVWR tests / 81/81 Release tests pass**, 0 warning, TRX SHA-256 `AE4B491EA40251649B8DB5FD4B120570525A388F5596ED73936EB7A1551194D3`). Minh chứng chi tiết tại [dvwr-core-phase1-4-evidence-20261217.md](reports/dvwr-core-phase1-4-evidence-20261217.md).

---

### DVWR-P5 — Deterministic Simulation Testing (DST) & Kiểm chứng Công bằng Kendall-Tau
- **Mục tiêu:** Xây dựng bộ kiểm thử mô phỏng xác định kiểu **FoundationDB** (Koopmans Mục 6.1) để chứng minh tính đúng đắn và độ công bằng trước khi triển khai mạng thật.
- **Đầu việc chi tiết:**
  1. Tạo project test **`tests/TixFlow.WaitingRoom.SimTests`** (hoặc tích hợp rõ ràng vào suite kiểm thử) với vòng lặp mô phỏng bước **1 ms** đúng theo trình tự Mục 6.1.3:
     - Tăng đồng hồ mô phỏng +1 ms → Kiểm tra bất biến trạng thái nhất quán (bỏ qua cửa sổ đang hồi phục sau node crash cho tới khi pass lại lần đầu) → Xử lý thông điệp mạng đến ở bước thời gian này → Chạy các timer (Eviction, Fault Detection, Cleanup) → Cho user mô phỏng `CheckIn` / `Leave` → Cho user mới `Join` → Kích hoạt sự cố (`NodeCrash` / `NodeJoin`) theo lịch đã sinh từ seed `runId` → Kiểm tra điều kiện dừng/timeout.
  2. Cấu hình ma trận **27 tổ hợp tham số** chuẩn của Bảng 6.1 Koopmans:
     - `StartingNodeCount = 8`, `Latency = Uniform(10ms, 20ms)`, `TicketRefresh = 600ms`, `PassExpiry = 0s` (và thêm biến thể `PassExpiry = 10s` sát thực tế bán vé), `FaultDetectionPeriod = 500ms`, `FaultDetectionTimeout = 200ms`, `EvictionInterval = 1000ms`, `TestDuration = 100s`.
     - `TargetUserCount ∈ {20, 100, INF}` × `TotalUserCount ∈ {100, 500, 2500}` × `NodesAddedRemoved ∈ {0, 1, 5}`.
  3. Tái sử dụng thư viện **`KendallTauFairness`** ($O(n \log n)$ đã có sẵn trong `TixFlow.Application`) để xuất trực tiếp khoảng cách **Normalized Kendall-Tau ($\tau$)** và tổng thời gian xả hàng cho từng tổ hợp (hỗ trợ chạy nhanh CI với 20–50 seed và chạy đầy đủ 1.000 lượt lặp như bảng A.1 để lấy số liệu báo cáo KLTN).
  4. **Mở rộng Advanced DST (Koopmans Mục 9.4):**
     - Mô phỏng người dùng rời hàng giữa chừng (*user dropouts* / đóng tab ngừng `CheckIn`).
     - Mô phỏng xử lý xen kẽ (*interlaced*) giữa thông điệp người dùng và thông điệp nội cụm.
     - Chạy thử nghiệm quy mô lớn **5.000 – 10.000 người dùng** (vượt giới hạn 2.500 user của framework cũ trong luận văn gốc).
- **Tiêu chí nghiệm thu:** 0 lỗi bất biến QPID/Membership trên toàn bộ tập seed; $\tau \le 0{,}005$ ở mọi ô của ma trận 27 tổ hợp; xuất bảng raw CSV + Markdown lưu vào `docs/reports/dvwr-dst-results.md`.
- **Trạng thái (19/12/2026): DONE** — Đã xây dựng `tests/TixFlow.WaitingRoom.SimTests` (vòng lặp bước 1 ms chuẩn Koopmans Mục 6.1.3, mạng `Uniform(10, 20)` ms non-FIFO, `SimulationInvariantMonitor`, `InterlacedTickDispatcher`, `DstMatrixRunner`, `DstReportWriter` và script `scripts/Run-DvwrDstBenchmark.ps1`). Đã phát hiện & sửa triệt để 2 lỗi thực tế trong `TixFlow.WaitingRoom.Core` nhờ DST: lỗi re-entrancy `QpidNodeEngine.FlushPendingDeleteMins` (`012407d`) và suy biến đường kính chuỗi `O(N)` của `SpanningTree` xuống `O(log N)` với `PreferredMaxDegree = 3` (`90311d4`). Kết quả kiểm chứng Release (0 warning): **48/48 `TixFlow.WaitingRoom.SimTests` pass** (TRX SHA-256 `654E499515213EAE34C820DD84FFB92070F18DDBB447B3E323413F3DF1D17A09`) + **81/81 `TixFlow.Api.Tests` hồi quy pass**; benchmark 27 tổ hợp × 10 seed (= 270 lượt) + 20 lượt Advanced DST (`PassExpiry = 10s`, dropout 25%, interlaced, **5.000 & 10.000 user**) đạt **0 lỗi bất biến** và biên độ Mean $\tau \in [0{,}000,\; 1{,}374 \times 10^{-3}] \le 0{,}005$. Minh chứng & CSV raw tại [dvwr-dst-results.md](reports/dvwr-dst-results.md) và [dvwr-dst-results.csv](reports/dvwr-dst-results.csv).

---

### DVWR-P6 — Node Runtime (`TixFlow.WaitingRoom.Node`), Interface Layer & Tích hợp TixFlow
- **Mục tiêu:** Đưa lõi `TixFlow.WaitingRoom.Core` ra chạy thực tế thành các tiến trình độc lập giao tiếp qua HTTP và kết nối liền mạch với TixFlow API, PostgreSQL và Next.js Frontend.
- **Đầu việc chi tiết:**
  1. **Xây dựng `src/TixFlow.WaitingRoom.Node` (.NET 8 Minimal API / Kestrel):**
     - Quản lý cấu hình `NodeId`, `ListenUrl`, `BootstrapPeerUrl` (để node mới tự gọi xin gia nhập cụm theo Mục 4.4), và khóa ký mật mã dùng chung.
     - Hỗ trợ đa suất diễn (**per-`eventSessionId` waiting room instances** độc lập trong cùng cụm node) đồng bộ policy từ PostgreSQL hoặc qua quản trị API.
     - Nhóm endpoint nội cụm (*Internal Cluster API*, bảo vệ bằng shared cluster secret / mTLS): `/internal/qpid/update`, `/internal/qpid/find-root`, `/internal/qpid/delete-min`, `/internal/tag/aggregate`, `/internal/swim/ping`, `/internal/membership/join`, `/internal/membership/tree-update`.
     - Nhóm endpoint phục vụ Interface (*Client Protocol API*): `/cluster/join`, `/cluster/checkin`, `/cluster/leave`, `/cluster/pass/refresh`, `/cluster/pass/release`, `/cluster/status` (giám sát cây khung, Root hiện tại, độ sâu hàng cục bộ).
  2. **Cập nhật Interface Layer trong `TixFlow.Api`:**
     - Thêm cấu hình **`WaitingRoom:Engine`** (`DistributedQpid` | `RedisFifo`) giúp chuyển đổi sạch giữa 2 kiến trúc để kiểm thử và đối chứng.
     - Cài đặt **`DistributedWaitingRoomRouter`** (hiện thực `IWaitingRoomStore` hoặc dịch vụ biên chuyên biệt):
       - `POST /api/v1/waiting-room/join`: xác thực JWT `Customer` + kiểm tra quota chống lạm dụng / Turnstile → chọn **node ngẫu nhiên** còn sống → trả `Ticket` đã ký cùng `pollAfterMs`, `positionEstimate`, `estimatedWaitSeconds`.
       - `GET /api/v1/waiting-room/status` (Check-in): đọc `Ticket` đã ký (qua header `X-Waiting-Room-Ticket` hoặc body/cookie) → định tuyến dính (*sticky routing*) tới đúng `ticket.node_id`; nếu node đó timeout/lỗi kết nối → tự động chọn 1 node ngẫu nhiên khác để **re-queue minh bạch theo `join_time`** mà không mất vị trí FIFO!
       - `POST /api/v1/waiting-room/leave` (hoặc tự động cấp khi `CheckIn` thấy đã `Evicted`): đổi `Ticket` đã xả lấy **`Pass`** ký mật mã (`X-Admission-Token`).
     - **Cầu nối Hold Gate (`POST /api/v1/holds` & AI `/confirm-hold`):**
       - Xác minh chữ ký `Pass`, đối chiếu `subject == jwtSub`, `eventSessionId`, hạn dùng và ràng buộc 1-1 với `(Idempotency-Key, requestHash)`.
       - Khi Hold commit thành công trên PostgreSQL (TTL cố định 10 phút), liên kết `Pass` với `HoldId` (không tự gia hạn Hold khi heartbeat để giữ nguyên quy tắc chống chiếm tồn kho vô hạn của TixFlow); khi Hold kết thúc (Paid / Cancelled / Expired), thông báo giải phóng `Pass` về cụm node để TAG lập tức mở slot cho người tiếp theo.
       - PostgreSQL ACID tiếp tục là lớp chốt chặn cuối cùng bảo chứng **`oversold = 0`**.
  3. **Cập nhật `tixflow-frontend`:**
     - Lưu trữ và xoay vòng `Ticket` mới nhất sau mỗi nhịp `CheckIn` (kèm giữ `previous_position_estimate` trong `sessionStorage` để vị trí hiển thị không bao giờ nhảy ngược lên).
     - Khi nhận tín hiệu đã xả hàng, tự động gọi `Leave` nhận `Pass` và gắn vào luồng tạo Hold / Checkout / AI Assistant.
- **Tiêu chí nghiệm thu:** Bộ test tích hợp cụm 3 process `TixFlow.WaitingRoom.Node` + `TixFlow.Api` + PostgreSQL chứng minh: (1) phân tải `Join` đều qua 3 node; (2) tắt nóng 1 node giữa lúc khách đang chờ → SWIM phát hiện, cây khung nối lại, khách chuyển sang node mới vẫn giữ đúng thứ tự FIFO theo `join_time`; (3) gửi `Pass` giả mạo hoặc vượt cổng Hold bị từ chối; (4) tranh vé cuối với 100 khách qua cổng → `oversold = 0`.
- **Trạng thái (19/12/2026): DONE** — Đã xây dựng hoàn chỉnh tiến trình HTTP độc lập `src/TixFlow.WaitingRoom.Node` (đa `eventSessionId`, `NodePeerDirectory`, `HttpClusterDispatcher`, `SessionWaitingRoomInstance`, `ClusterSessionManager`, `NodeTimerHostedService`, `NodeBootstrapHostedService`, xác thực `X-Cluster-Secret`, đầy đủ endpoint `/internal/*` và `/cluster/*`), tích hợp công tắc Dual-Engine `WaitingRoom:Engine = DistributedQpid | RedisFifo` cùng `DistributedWaitingRoomRouter` (sticky routing + failover re-queue), `DistributedPassIntentLedger`, cầu nối `BookingAdmissionGate` và đồng bộ policy `WaitingRoomController` trong `TixFlow.Api`, đồng thời cập nhật `tixflow-frontend` lưu/xoay vòng `Ticket` ký mật mã (`X-Waiting-Room-Ticket`) và hiển thị trạng thái chuyển nút dự phòng. Kết quả kiểm chứng Release (0 warning): toàn bộ 10/10 project `TixFlow.sln` build sạch; **91/91 `TixFlow.Api.Tests` pass** (gồm cụm 3 Kestrel HTTP node sống, hot-kill failover re-queue, chống bypass Hold Gate và tranh vé cuối 100 user `oversold = 0`, TRX SHA-256 `34ABAC352641D2E094BB8BF9AB7EFE4D7EE34485C319742A89636BB554CA8925`); `tixflow-frontend` đạt **6/6 unit test**, `tsc --noEmit` và `next build` (Next 16.4.6). Minh chứng chi tiết tại [dvwr-phase6-runtime-evidence-20261219.md](reports/dvwr-phase6-runtime-evidence-20261219.md).

---

### DVWR-P7 — Cải tiến Production (Future Work Ch. 9 & Điều tiết Lưu lượng Kiểm soát bằng AI Cao/Thấp)
- **Mục tiêu:** Khắc phục các hạn chế thực tế được chính Koopmans nêu ở Chương 9 và tích hợp trọn vẹn **chức năng điều tiết lưu lượng kiểm soát bằng AI** khi phát hiện **lưu lượng cao / lưu lượng thấp** (kết hợp Adaptive Phase 08 + AI Predictive Phase 09A).
- **Đầu việc chi tiết:**
  1. **7A — Ước lượng vị trí & ETA chính xác hơn (Koopmans Mục 9.1):**
     - Thay thế công thức sơ khai `local_pos * N` (vốn sai lệch lớn khi gần đầu hàng, ví dụ người đứng #1 bị báo #8 trên cụm 8 node) bằng việc đính kèm **histogram / phân vị thời gian gia nhập gọn nhẹ** (ví dụ 16–32 bucket theo `join_time`) trong gói tin **TAG Aggregation** định kỳ → phát tán tóm tắt ngược xuống cây khung để mọi node ước lượng chính xác thứ hạng toàn cục của `ticket.join_time`.
     - Giữ cơ chế hiển thị đơn điệu `min(currentEstimate, ticket.previous_position_estimate)` và tính **`estimatedWaitSeconds`** theo tốc độ xả trung bình trượt thực tế của TAG.
  2. **7B — Cơ chế Fast-path User Slots cho chế độ Lưu lượng Thấp (Koopmans Mục 9.2):**
     - Cài đặt cơ chế **Fast-path User Slots** phân bổ qua TAG từ QPID Root xuống từng node: khi lưu lượng thấp và hàng chờ rỗng, khách gọi `Join` tại node còn slot được cấp ngay `Pass` đi thẳng (*Direct / Frictionless*), không phải chờ qua trang phòng chờ.
     - Khi hết slot hoặc nhận tín hiệu siết từ bộ điều khiển AI, mọi node thu hồi `fastPathSlots = 0` và chuyển mượt sang xếp hàng QPID.
  3. **7C — Bộ Điều tiết Lưu lượng Kiểm soát bằng AI (Phát hiện Lưu lượng Cao / Thấp & Điều chỉnh Động):**
     - Xây dựng **AI Traffic Regime Classifier & Controller** chạy ngoài đường request (cửa sổ 10–30 giây), tổng hợp đồng thời: (a) dự báo tải 1 / 5 / 15 phút (`predictedJoinsPerSecond`, `predictedStatusRps`, `predictedHoldRps`, `confidence`, `dataQuality`) và (b) tín hiệu sức khỏe thực tế của TixFlow (Hold p95/p99, tỷ lệ 429/5xx, DB probe, Worker/RabbitMQ outbox lag).
     - Phân loại 3 chế độ lưu lượng kèm **hysteresis** chống nhấp nháy (*oscillation*):
       - **Chế độ Lưu lượng CAO / Sắp đột biến (`High / Surge`):** Lập tức thu hồi `fastPathSlots = 0` để kích hoạt phòng chờ chủ động trước khi bão chạm DB; co hẹp sớm `desired_user_count` trong biên khóa cứng (`BoundedAuto`); giãn nhẹ `next_refresh_time` để ngăn bão polling; phát cảnh báo vận hành kèm `reasonCodes`.
       - **Chế độ Lưu lượng BÌNH THƯỜNG (`Normal`):** Giữ `desired_user_count` tối ưu theo sức tải thực tế và giữ nhịp refresh chuẩn.
       - **Chế độ Lưu lượng THẤP / Hậu cao điểm (`Low / Recovery`):** Khi dự báo tải giảm ổn định và hệ thống `Healthy` qua 3 cửa sổ liên tiếp, mở rộng dần `desired_user_count` (+10%/cửa sổ) để xả cạn hàng chờ; khi hàng chờ rỗng và tải tiếp tục thấp, cấp phát `fastPathSlots > 0` để khách vào trực tiếp không phải chờ.
     - Bảo đảm **3 lớp an toàn cứng:** công thức `effectiveTarget = min(clamp(AI_Target, C_min, C_max), deterministicSafeTarget)`; chế độ vận hành phân tầng **`Shadow` → `Advisory` → `BoundedAuto`** (có kill switch, pin SHA-256 model); tự động **fallback** tức thì về bộ điều khiển thích ứng xác định khi model lỗi, timeout, `confidence` thấp hoặc metric quá hạn (`Stale`).
- **Tiêu chí nghiệm thu:** DST + integration test chứng minh: (1) sai số ước lượng vị trí ở top-10 giảm mạnh so với `local_pos * N`; (2) khi mô phỏng tải thấp → kích hoạt `fastPathSlots` đi thẳng không ma sát; (3) khi mô phỏng sắp có spike tải cao → AI thu hồi fast-path và co hẹp `desired_user_count` *trước khi* p95 DB vượt ngưỡng; (4) khi tải rút → mở rộng dần theo hysteresis không dao động; (5) khi tiêm lỗi model/stale/DB suy giảm → fallback an toàn, giữ nguyên $\tau \le 0{,}005$ và `oversold = 0`.
- **Trạng thái (19/12/2026): DONE** — Đã triển khai trọn vẹn cả 3 trụ cột trong `TixFlow.WaitingRoom.Core`, `TixFlow.WaitingRoom.Node`, `TixFlow.Api` và `tixflow-frontend`: **(7A)** `JoinTimeHistogram` (head sample 16 phần tử + 16 bucket bảo toàn tổng) & `TagDisseminationMessage` phát tán histogram + tốc độ xả EMA (`ObservedEvictionRatePerSecond`) xuống toàn cây khung; **(7B)** `WaitingRoomPass.CreateFastPath` + phân bổ deterministic *Fast-path User Slots* qua TAG chỉ khi hàng rỗng và thu hồi cục bộ tức thì khi cao tải; **(7C)** `AiTrafficRegulator` & `DistributedTrafficRegulatorService` (`HighSurge` / `Normal` / `Low`, hysteresis 2/3 cửa sổ, `+10%` recovery step, `Shadow → Advisory → BoundedAuto`, công thức khóa cứng, kill switch & fallback tự động, endpoint `/waiting-room-policy/ai-control`, 5 metric Prometheus `tixflow_dvwr_*` và UI `WaitingRoomPanel` hiển thị nhãn vào thẳng/cao tải AI). Đồng thời xử lý dứt điểm 2 lỗi phân tán phát hiện qua DST (`InFlightDeleteMinCount` bảo toàn `Dispatched - Completed` và retry bootstrap khi peer crash giữa đường truyền). Kết quả kiểm chứng Release (0 warning): **100/100 `TixFlow.Api.Tests` pass** (TRX SHA-256 `46281AAF9B6861F2829B9AFF09BCCB8B7C106FA4E5EF7A505FDC01989115D36D`), **51/51 `TixFlow.WaitingRoom.SimTests` pass** (TRX SHA-256 `2433EEFB75C248E2D6B8BE34EFE7E2499932E9AC9DCD43CFADF146B8A10A3076`), `tixflow-frontend` đạt **8/8 unit test**, `tsc --noEmit` và `next build` (24/24 route). Minh chứng chi tiết tại [dvwr-phase7-ai-control-evidence-20261219.md](reports/dvwr-phase7-ai-control-evidence-20261219.md).

---

### DVWR-P8 — Benchmark Nhanh & Kiểm chứng Số liệu bằng Rust (Reference `zegevlier/waitingroom` & Rust Harness)
- **Mục tiêu:** Sử dụng trực tiếp ngôn ngữ **Rust** (`cargo --release`, tham chiếu mã nguồn gốc của luận văn tại `https://github.com/zegevlier/waitingroom`) để **chạy benchmark tốc độ cao**, tái lập & kiểm chứng toàn bộ bảng số liệu của Koopmans (2024) trên phần cứng thực đo của đề tài, đồng thời tạo **đường chuẩn đối chiếu chéo (*Cross-Implementation Ground Truth*)** cho cài đặt DVWR của TixFlow.
- **Tính linh hoạt thực thi:** Có thể chạy **sớm hoặc song song** ngay sau khi chốt đặc tả để khóa bộ số liệu tham chiếu Rust trước, sau đó chạy vòng đối chiếu trực tiếp với `TixFlow.WaitingRoom.Node` (.NET 8) ngay khi hoàn tất `DVWR-P6/P7`.
- **Đầu việc chi tiết:**
  1. **Tái lập bộ Benchmark DST tốc độ cao bằng Rust (Bảng 6.1 & Phụ lục A.2):**
     - Biên dịch bản `--release` của mô phỏng xác định trên Rust (`benchmarks/rust-waitingroom/`), chạy đầy đủ **27 tổ hợp × 1.000 lượt lặp (= 27.000 simulation runs)** với tốc độ native (không chi phí GC).
     - Kiểm chứng lại toàn bộ số liệu gốc: khoảng cách **Normalized Kendall-Tau ($\tau$)** kỳ vọng nằm trong vùng $[3{,}01\times 10^{-5},\; 8{,}43\times 10^{-4}]$ (đều $\le 0{,}005$) và tổng thời gian xả mô phỏng (ms); xuất raw CSV + biểu đồ (tương đương Hình 6.1–6.3 của Koopmans).
  2. **Tái lập Benchmark Live Multi-Node bằng Rust (Bảng 6.2 — 3 / 8 / 16 node):**
     - Khởi chạy cụm **3, 8 và 16 tiến trình node Rust** độc lập giao tiếp qua HTTP; dùng **Rust async load generator** (`tokio`/`reqwest`) bắn tải **5.000 người dùng (tối đa 500 đồng thời)**, lặp 3 lượt độc lập mỗi cấu hình.
     - Thu thập và đối chiếu: thời gian hoàn tất từng run (s), thông lượng trung bình (`users/s` — tham chiếu luận văn: 36,3 / 33,4 / 23,4 users/s trên 2 vCPU / 8 GB RAM), độ trễ `p50/p95/p99`, mức bão hòa CPU/RAM và **Kendall-Tau end-to-end ($\tau_{\text{e2e}}$)**.
  3. **Đối chiếu chéo Rust Reference vs TixFlow DVWR (.NET 8) & Tùy chọn Node Rust Plug-in:**
     - Dùng chính **Rust load generator** ở bước 2 bắn cùng kịch bản 5.000 user vào cả **(a) cụm Rust tham chiếu** và **(b) cụm `TixFlow.WaitingRoom.Node` (.NET 8)** trên cùng cấu hình CPU/RAM để đối chiếu công bằng về thông lượng, tail latency, bộ nhớ và $\tau_{\text{e2e}}$.
     - Kiểm tra tính đúng đắn số liệu giữa hai bản cài đặt (*cross-verification*): đảm bảo sai lệch hành vi thuật toán QPID/TAG/SWIM bằng 0.
     - *(Tùy chọn mở rộng)* Đánh giá phương án cắm trực tiếp cụm **Rust Waiting Room Node** phía sau lớp Interface `TixFlow.Api` nếu môi trường VPS thực tế cần tiết kiệm RAM tối đa trong khi vẫn giữ toàn bộ lõi Booking/PostgreSQL/AI bằng .NET 8.
- **Tiêu chí nghiệm thu:** Hoàn tất đủ 27.000 lượt DST và 3×3 cấu hình Live (3/8/16 node) trên Rust với raw CSV/JSON + thông số phần cứng tái lập; $\tau \le 0{,}005$; lập bảng đối chiếu số liệu **Koopmans (2024) vs Rust Re-run vs TixFlow DVWR** lưu tại `docs/reports/dvwr-rust-benchmark.md`.
- **Trạng thái (20/12/2026): DONE** — Đã xây dựng bộ benchmark & đối chiếu chéo Rust `benchmarks/rust-waitingroom/harness` (`dvwr-load-harness`, 2/2 unit test pass, 0 warning, `--release`) cùng 2 script tự động `scripts/Run-DvwrRustDstBenchmark.ps1` và `scripts/Run-DvwrCrossLiveBenchmark.ps1` trên mã nguồn tham chiếu `zegevlier/waitingroom` (`live-testing` @ `3d1fbeb`, chỉ chạy `cargo update -p metrics` cho `rustc 1.97.1`). **(1) DST 27.000 lượt (Rust `--release`):** hoàn tất `26.996/27.000` lượt trong `879,89s` (4 seed timeout trùng đặc tính gốc), 0 vi phạm bảo toàn user, 100% lượt đạt $\tau \le 0{,}005$, Mean $\tau \in [3{,}01 \times 10^{-5},\; 8{,}45 \times 10^{-4}]$ khớp sát Koopmans Bảng 6.1 với $|\Delta \tau|_{\max} = 7{,}08 \times 10^{-6}$ (CSV SHA-256 `7C5CC62446ECD4856DA7843C41A4EB027C2CBFE85336E8B66192116DB7CBA0DC`). **(2) Live Multi-Node 3 / 8 / 16 node × 3 lượt (5.000 user, 500 concurrent):** tổng 18/18 lượt = **90.000 user** đạt `0 lỗi`, `0 retry`, `0 requeue` và $\tau_{\text{evict,strict}} = 0{,}000$ trên cả hai cụm — Rust đạt `47,98 / 47,98 / 47,98 users/s` (`1,49 → 2,06 → 3,19 cores`, `49–55 MB RAM/node`), còn `TixFlow.WaitingRoom.Node` (.NET 8) đạt `46,55 / 46,56 / 40,24 users/s` (`1,48 → 2,46 → 3,15 cores`, `175–216 MB RAM/node`, p50 `2,32–3,06 ms`, CSV SHA-256 `C4C9F7E443F3D6DB7DAF0FE10C1EFD90EEB66D493A71D0552FE127EFF38FA7D6`). Báo cáo đối chiếu đầy đủ **Koopmans (2024) vs Rust Re-run vs TixFlow DVWR** tại [dvwr-rust-benchmark.md](reports/dvwr-rust-benchmark.md).

---

### DVWR-P9 — Live Multi-Node TixFlow (3 / 8 / 16 Node) & Chiến dịch Benchmark Đối chứng 4 Biến thể
- **Mục tiêu:** Đánh giá thực nghiệm trên hệ thống TixFlow tích hợp đầy đủ (đa tiến trình thực tế + PostgreSQL ACID + Hold/Checkout/Payment + AI điều tiết cao/thấp) và đối chứng khoa học với kiến trúc Redis cũ.
- **Đầu việc chi tiết:**
  1. Dựng cấu hình Docker Compose có giới hạn CPU/RAM rõ ràng cho cụm **3 node, 8 node và 16 node** `TixFlow.WaitingRoom.Node` kết nối với `TixFlow.Api`, Nginx và PostgreSQL (`docker-compose.dvwr.scale.yml`).
  2. **Thực nghiệm 1 — Tái lập Live Throughput Scaling trên TixFlow (Koopmans Bảng 6.2):**
     - 5.000 người dùng (tối đa 500 đồng thời), chạy 3 lượt độc lập trên mỗi cấu hình **3 / 8 / 16 node** (có thể chạy song song bằng **k6** và **Rust load harness** từ `DVWR-P8`); đo tổng thời gian xả, thông lượng trung bình (`users/s`), mức sử dụng CPU/RAM và chỉ số Kendall-Tau end-to-end ($\tau_{\text{e2e}}$).
     - Ghi nhận sự đánh đổi giữa số node (số hop của `deleteMin`) và thông lượng/khả năng mở rộng bộ nhớ.
  3. **Thực nghiệm 2 — Diễn tập Chaos / No-SPOF Failover:**
     - Giữa đợt flash crowd 5.000 người dùng, dừng đột ngột 1–2 node Waiting Room (gồm cả kịch bản dừng đúng QPID Root).
     - Đo thời gian phát hiện lỗi SWIM, thời gian hội tụ cây khung, tỷ lệ người dùng được re-queue thành công, $\tau_{\text{e2e}}$, và xác nhận `oversold = 0`.
  4. **Thực nghiệm 3 — Chiến dịch k6 So sánh 4 Biến thể (Đóng góp nổi bật của KLTN):**
     - Chạy cùng kịch bản flash sale (5.000 join / 1.000 lượt mua / 50 vé thật, 3 lượt độc lập) + kịch bản biến thiên tải 3 pha (*Low Traffic → Flash Surge → Post-Surge Low*) trên cùng phần cứng cho 4 biến thể:
       1. **`Disabled`** (Không phòng chờ — đập thẳng Booking API)
       2. **`RedisFifo`** (Phòng chờ tập trung Redis Lua FIFO — kiến trúc cũ của TixFlow)
       3. **`DistributedQpid` (Tĩnh)** (Phòng chờ phân tán QPID + SWIM + TAG với tham số tĩnh kiểu Koopmans)
       4. **`DistributedQpid + AI Control`** (QPID + SWIM + TAG kết hợp điều tiết lưu lượng AI cao/thấp: Fast-path lúc thấp tải + co giãn chủ động lúc cao tải)
     - Báo cáo song song: Hold p50/p95/p99, Status/CheckIn p95, Join→Decision p95, thời gian chờ ở pha thấp tải (chứng minh giảm ma sát), Throughput, Kendall-Tau $\tau_{\text{e2e}}$, Hành vi khi 1 node/Redis sập, và Bất biến `oversold = 0`.
- **Tiêu chí nghiệm thu:** Toàn bộ số liệu có raw artifact, manifest hash tái lập được, `oversold = 0`, $\tau_{\text{e2e}} \le 0{,}005$, và báo cáo tổng hợp lưu tại `docs/reports/dvwr-live-benchmark.md`.
- **Trạng thái (20/12/2026): DONE** — Đã xây dựng cấu hình Docker Compose có giới hạn CPU/RAM tường minh [docker-compose.dvwr.scale.yml](../docker-compose.dvwr.scale.yml) (`--profile nodes-3|5|8|16`, `0.5 vCPU / 256 MiB / node`, Workstation GC) kèm [src/TixFlow.WaitingRoom.Node/Dockerfile](../src/TixFlow.WaitingRoom.Node/Dockerfile), mô hình dự báo AI ghim SHA-256 [dvwr-forecast-model.json](../infrastructure/load/dvwr-forecast-model.json), 2 bộ kịch bản k6 ([dvwr-phase9-flashsale.js](../load/dvwr-phase9-flashsale.js), [dvwr-phase9-three-phase.js](../load/dvwr-phase9-three-phase.js)) và script điều phối tự động [Invoke-DvwrPhase9Campaign.ps1](../scripts/Invoke-DvwrPhase9Campaign.ps1). Đồng thời phát hiện & khắc phục 3 vấn đề thực tế qua Chaos sống: lan truyền `KnownPeers` qua `POST /internal/peers/sync`, điều chỉnh tham số SWIM live-container (`1000ms / 1500ms`), bọc fallback Redis telemetry trong `BookingAdmissionGate`, bổ sung `AlignEvictionToWallClock` + `ClusterDispatcherWorkers = 12` (**67/67 DVWR tests pass**, `0 warning`). Kết quả thực nghiệm trên **20 lượt Docker cô lập** (`verify.sql` violations = **0**, **`oversold = 0` trên 20/20 lượt**): **(1) Chaos / No-SPOF:** giết sống QPID Root (`dvwr-node-1`) trên cụm 5 node → SWIM phát hiện `4.584 ms`, hội tụ Root mới `dvwr-node-4` sau `15.399 ms`, `400/400` admitted, `50/50` holds; giết Redis giữa chừng → `RedisFifo` chết **100%**, `DistributedQpid` hoàn tất `1.000/1.000` joins & `50/50` holds ([dvwr-phase9-chaos.csv](reports/dvwr-phase9-chaos.csv)). **(2) Flash Sale 4 biến thể (5.000 join / 1.000 mua / 50 vé × 3 lượt = 12 lượt):** `Hold p50` giảm từ `862,05 ms` (`Disabled`) xuống `20,51 ms` (`RedisFifo`), **`14,89 ms`** (`DistributedQpid` tĩnh — **57,9×**) và **`17,05 ms`** (`DistributedQpid + AI` — **50,6×**); `Status p95` giảm từ `63,8 ms` xuống `41,7 ms` / **`38,1 ms`**; $\tau_{\text{evict,strict}} = \mathbf{0{,}000}$ trên toàn bộ Pass ký mật mã ([dvwr-phase9-flashsale.csv](reports/dvwr-phase9-flashsale.csv)). **(3) Biến thiên 3 pha (`Low → Flash Surge → Low`):** ở pha thấp tải, `DistributedQpid + AI Control` cấp **`71/71` (100%) Fast-Path** với độ trễ **`13 ms` p50 / `23 ms` p95** (**giảm 133×** so với `RedisFifo` `1.738 ms` và `DistributedQpid` tĩnh `1.728 ms`), đồng thời thu hồi tức thì lúc surge (`81` mẫu `HighSurge`) giữ **`Hold p50 = 39,97 ms`** (**7,9× nhanh hơn `Disabled`**) và hồi phục `Low` qua hysteresis ([dvwr-phase9-three-phase.csv](reports/dvwr-phase9-three-phase.csv)). Báo cáo đầy đủ tại [dvwr-live-benchmark.md](reports/dvwr-live-benchmark.md).

---

### DVWR-P10 — Hoàn thiện E2E, Live AI, Triển khai VPS & Hồ sơ KLTN Cuối kỳ
- **Mục tiêu:** Đóng toàn bộ các cổng bàn giao còn lại của dự án TixFlow trên nền kiến trúc DVWR mới.
- **Đầu việc chi tiết:**
  1. Chạy nghiệm thu trình duyệt End-to-End (`AUTH-01..15`, `APP-02..28`) kèm luồng chờ DVWR thật trên desktop/mobile (gồm thử nghiệm reload trang và failover node).
  2. Chạy đánh giá **AI Booking Assistant** với `OPENAI_API_KEY` thật trên 20 kịch bản (`phase11-cases.json`) và chấm điểm semantic/tool/latency/cost.
  3. Triển khai toàn bộ stack (cụm 3–5 node `TixFlow.WaitingRoom.Node` + `TixFlow.Api` + `Worker` + `Frontend` + PostgreSQL + RabbitMQ + Keycloak + Nginx TLS + Prometheus/Grafana) lên **VPS thật**; bổ sung dashboard Grafana cho DVWR (QPID tree iteration, Root NodeId, số hop trung bình, SWIM ping RTT, TAG aggregation duration, Kendall-Tau, active passes) và diễn tập Backup/Restore đo RTO/RPO.
  4. Cập nhật cuốn **Báo cáo KLTN 6 chương**, xuất `openapi.json` cuối cùng, quay **video demo 8–12 phút** (trình diễn trực tiếp kịch bản kill 1 node Waiting Room giữa lúc xếp hàng mua vé mà hệ thống vẫn tự phục hồi công bằng và không oversell), và chốt slide bảo vệ.
- **Trạng thái (20/12/2026): LOCAL ENGINEERING GATE DONE (còn 3 cổng ngoài hạ tầng local)** — Đã hoàn tất trọn vẹn phần kỹ thuật, quan sát vận hành, nghiệm thu E2E và hồ sơ KLTN trên máy local: (1) bổ sung `GET /internal/metrics` Prometheus (19 chuỗi metric) trên `TixFlow.WaitingRoom.Node`, tích hợp cụm 3 nút DVWR vào [docker-compose.production.yml](../docker-compose.production.yml), `.env.production.example`, `prepare.py`, CI `.github/workflows/production.yml`, `prometheus.yml`, `alerts.yml` (17 rules, `promtool` pass) và `dashboard.json` (14 panels, 6 panel DVWR), đạt **70/70 DVWR API tests + 51/51 SimTests + 9/9 deploy unit tests**; (2) nghiệm thu full-stack trên `tixflow-acceptance` + 3 nút DVWR (`docker-compose.dvwr.local.yml`): `5/5` accounts, `10/10` auth access, **`28/28` ma trận ownership 8 ID**, DVWR Hold Gate → Checkout → QR PNG, chặn trùng ghế Reserved `409`, check-in QR thật (`200 → lặp 409 → khác Org 404`), `docker kill` sống `dvwr-node-1` → failover tức thì sang `dvwr-node-2` (`requeuedOnFailover=true`), `verify.sql` = `0 vi phạm (oversold=0)`, và 6 kịch bản trình duyệt thật (`http://localhost:3000` desktop + mobile `390×844` + OIDC PKCE `S256` redirect); (3) xuất mới [openapi.json](release/openapi.json) (**62 endpoints**) và đồng bộ [thesis-report.md](release/thesis-report.md), [diagrams.md](release/diagrams.md), [api-guide.md](release/api-guide.md), [demo-script.md](release/demo-script.md), [defense-outline.md](release/defense-outline.md), [release-checklist.md](release/release-checklist.md). Minh chứng chi tiết tại [dvwr-phase10-acceptance-evidence-20261220.md](reports/dvwr-phase10-acceptance-evidence-20261220.md). **Còn 3 cổng phụ thuộc ngoài hạ tầng local:** cắm `OPENAI_API_KEY` thật chấm 20 case AI, deploy VPS thật (DNS/HTTPS + Restore Drill), và quay video 8–12 phút + định dạng Word mẫu trường.

---

## 5. Cấu trúc Dự án Đề xuất khi Triển khai

```text
tixflow-backend/
├── src/
│   ├── TixFlow.WaitingRoom.Core/          # [MỚI — DVWR-P1..P4, P7] Lõi xác định thuần C# (QPID, TAG, SWIM, SpanningTree, Ticket/Pass)
│   ├── TixFlow.WaitingRoom.Node/          # [MỚI — DVWR-P6..P7] Tiến trình Node độc lập chạy HTTP/gRPC cho cụm DVWR
│   ├── TixFlow.Application/WaitingRoom/   # Giữ IWaitingRoomStore, KendallTauFairness, WaitingRoomEstimates
│   ├── TixFlow.Infrastructure/WaitingRoom/# Giữ RedisWaitingRoomStore (Baseline) + thêm DistributedWaitingRoomClient/Router
│   └── TixFlow.Api/Modules/WaitingRoom/   # Interface API (/join, /status, /leave), Hold Gate & switch Engine (DistributedQpid | RedisFifo)
├── benchmarks/
│   └── rust-waitingroom/                  # [MỚI — DVWR-P8] Bản Rust tham chiếu (zegevlier/waitingroom) + Rust async load harness kiểm chứng nhanh DST & 3/8/16-node
├── tests/
│   ├── TixFlow.WaitingRoom.SimTests/      # [MỚI — DVWR-P5] Deterministic Simulation Testing (1ms tick, 27 combinations, Kendall-Tau)
│   └── TixFlow.Api.Tests/                 # Giữ toàn bộ 156+ test cũ + bổ sung multi-node DVWR integration tests
└── docker-compose.dvwr.scale.yml          # [MỚI — DVWR-P9] Topology 3 / 8 / 16 Waiting Room Nodes + TixFlow API + k6
```
