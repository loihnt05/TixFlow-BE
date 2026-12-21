# TixFlow — Thiết kế, Triển khai và Thực nghiệm Hệ thống Đặt vé Trực tuyến có Kiểm soát Đồng thời và Phòng chờ Ảo Phân tán

- **Bản thảo kỹ thuật & học thuật phục vụ Khóa luận Tốt nghiệp** · Cập nhật: **20/12/2026** *(tích hợp trọn vẹn kiến trúc Dual-Engine Virtual Waiting Room — gồm nhánh đối chứng cơ sở `RedisFifo` và kiến trúc mục tiêu **Distributed Virtual Waiting Room (DVWR — QPID + SWIM + TAG + AI Traffic Control, `DVWR-P1` → `DVWR-P10`)**, 290 lượt C# DST, 27.000 lượt Rust DST + 18 lượt Live Rust vs .NET 8, 4 kịch bản Chaos No-SPOF, 16 lượt k6 đối chứng 4 biến thể, nghiệm thu full-stack `DVWR-P10` và quan sát Prometheus/Grafana)*.
- **Ghi chú trung thực phạm vi:** Toàn bộ số liệu thực nghiệm trong báo cáo đều truy vết trực tiếp về file raw CSV/JSON/TRX có mã băm SHA-256 trong repository. Ba cổng phụ thuộc tài nguyên bên ngoài (đánh giá AI với `OPENAI_API_KEY` thật, triển khai VPS thật có tên miền/HTTPS + diễn tập Restore đo RTO/RPO thật, và quay video thao tác 8–12 phút) được giữ nguyên trung thực ở Chương 5–6; không trình bày kết quả local hay cấu hình VPS chuẩn bị sẵn như SLA production. Tác giả chỉ cần điền bìa/thông tin sinh viên – giảng viên hướng dẫn theo mẫu Khoa Công nghệ Phần mềm (ĐH CNTT – ĐHQG-HCM) trước khi nộp.

---

## Tóm tắt

TixFlow triển khai hệ thống đặt vé sự kiện trực tuyến đa suất diễn hỗ trợ hai dạng tồn kho: vé theo số lượng (*General Admission — GA*) và vé chọn ghế cố định (*Reserved Seating*). Bài toán cốt lõi là bảo toàn tính bất biến tồn kho (`oversold = 0`), loại bỏ điểm lỗi đơn (*No-SPOF*) và duy trì công bằng hàng chờ ($\tau \le 0{,}005$) khi hàng nghìn yêu cầu truy cập đồng thời tại thời điểm mở bán cao điểm (*flash sale*), đồng thời triệt tiêu ma sát chờ không cần thiết khi lưu lượng thấp.

Kiến trúc TixFlow kết hợp bốn lớp phối hợp chặt chẽ: (1) **Phòng chờ ảo Phân tán Dual-Engine (`WaitingRoom:Engine = DistributedQpid | RedisFifo`)** — với kiến trúc mục tiêu **DVWR** xây trên hàng đợi ưu tiên phân tán **Modified QPID**, tổng hợp & xả hàng cây **TAG Aggregation**, phát hiện lỗi **Simplified SWIM** & **Dynamic Spanning Tree Membership** (`TixFlow.WaitingRoom.Core` + `TixFlow.WaitingRoom.Node`), mã thông báo `Ticket`/`Pass` ký mật mã HMAC-SHA256 không phụ thuộc DB/Redis, cùng **Bộ điều tiết lưu lượng kiểm soát bằng AI** tự động chuyển chế độ `HighSurge` / `Normal` / `Low` (cấp *Fast-path User Slots* khi tải thấp, thu hồi tức thì và co giãn có biên khi cao tải); nhánh **Redis Lua Strict FIFO** (`RedisFifo`) được giữ nguyên làm đối chứng cơ sở; (2) **Lõi giao dịch đặt vé trên PostgreSQL 16** (*Single Source of Truth*) dùng khóa thứ tự định danh chống deadlock, conditional update, partial unique index và Idempotency Ledger; (3) **Worker bất đồng bộ với Transactional Outbox / Consumer Inbox** qua RabbitMQ để phát hành vé QR bảo mật và hoàn tồn đúng một lần; và (4) **AI Booking Assistant** dùng 4 typed tool chỉ đọc kèm cổng xác nhận (*Confirmation Token*) gắn với người dùng.

Về kiểm chứng định lượng: (a) **Kiểm thử tự động & Mô phỏng xác định (DST):** 70/70 test DVWR Core/Cluster/Hold Gate + 51/51 `TixFlow.WaitingRoom.SimTests` (290 lượt DST 1 ms tới 10.000 user, 0 lỗi bất biến, $\tau \in [0{,}000,\; 1{,}374\times 10^{-3}] \le 0{,}005$); (b) **Đối chiếu chéo Rust (`zegevlier/waitingroom`) vs TixFlow (.NET 8):** 27.000 lượt Rust DST khớp Bảng 6.1 Koopmans với $|\Delta\tau|_{\max} = 7{,}08\times 10^{-6}$, và 18/18 lượt Live 3/8/16 node (90.000 user, 0 lỗi, $\tau_{\text{evict,strict}} = 0{,}000$); (c) **Chaos No-SPOF & k6 4 Biến thể (20/20 lượt Docker `oversold = 0`):** giết sống QPID Root trên 5 node → SWIM phát hiện sau **4,58 s**, bầu Root mới sau **15,40 s**, `400/400` admitted; giết Redis → `RedisFifo` chết 100%, `DistributedQpid` vẫn hoàn tất `1.000/1.000`; trong Flash Sale 5.000 join, `Hold p50` giảm **50,6×–57,9×** (`862,05 ms → 14,89–17,05 ms`) và $\tau_{\text{evict,strict}} = 0{,}000$; trong kịch bản biến thiên 3 pha `Low → Surge → Low`, nhánh `DistributedQpid + AI Control` cấp **100% Fast-Path (`71/71`)** giảm **133×** độ trễ pha thấp tải (`1.728 ms → 13 ms`) đồng thời thu hồi tức thì lúc surge giữ `Hold p50 = 39,97 ms` (**7,9×** nhanh hơn `Disabled`); và (d) **Nghiệm thu full-stack `DVWR-P10`:** 5/5 tài khoản Keycloak, 10/10 auth access, 28/28 ma trận ownership 8 ID, check-in QR + chặn quét trùng 409, `docker kill` node DVWR failover sống, kiểm duyệt trình duyệt desktop/mobile + OIDC PKCE `S256`, 14 panel Grafana và 62 endpoint trong `openapi.json`.
---

## Chương 1 — Bài toán, Phạm vi và Tổng quan Nghiên cứu

### 1.1. Đặt vấn đề và mục tiêu

Trong các đợt mở bán vé sự kiện có nhu cầu cao, hàng nghìn người dùng đồng thời gửi yêu cầu chọn ghế hoặc mua những vé cuối cùng trong vài giây đầu tiên. Năm nhóm rủi ro kỹ thuật xuất hiện đồng thời:
1. **Bán vượt tồn kho (*overselling*) và đặt trùng ghế (*double-booking*)** do race condition khi đọc/ghi đồng thời;
2. **Bão truy cập (*thundering herd*) và nghẽn khóa cơ sở dữ liệu** làm tăng vọt độ trễ đuôi (`p95`/`p99`) và cạn connection pool;
3. **Deadlock** khi nhiều giao dịch giữ đồng thời nhiều hạng vé/ghế theo thứ tự khác nhau;
4. **Gửi lặp yêu cầu (*retry storm*) và tranh chấp biên thời gian** giữa callback thanh toán với Worker thu hồi Hold hết hạn;
5. **Quét trùng vé QR tại cổng soát vé** và rủi ro lạm dụng/vượt cổng API.

Các mục tiêu được cụ thể hóa thành các bất biến cứng (*invariants*): `0 <= held + sold <= total` (`oversold = 0`); mỗi ghế chỉ có tối đa một allocation đang hoạt động; retry cùng `Idempotency-Key` không nhân đôi hold/order/settlement; cancel/expiry không hoàn tồn hai lần; phát hành vé trùng thông điệp không sinh thêm vé; phân quyền và ownership được thực thi tại API; và khi bật Virtual Waiting Room, `ActiveUsers <= maxConcurrentAdmissions` cùng thứ tự cấp lượt FIFO được bảo toàn.

### 1.2. Tổng quan nghiên cứu học thuật và công trình liên quan (*Related Work*)

Phân tích chi tiết và danh mục tài liệu tham khảo đầy đủ nằm tại [Tổng quan nghiên cứu & Tài liệu tham khảo](../related-work-and-bibliography.md). Tài liệu học thuật công khai về phòng chờ ảo phân tán hiện còn ít [1]; phần lớn triển khai thực tế thuộc các nền tảng thương mại đóng mã nguồn hoặc gắn chặt hạ tầng đám mây:

- **Cloudflare Waiting Room [10][11]:** Xếp người dùng vào các bucket 1 phút trên Workers và Durable Objects, xả theo bucket và chọn ngẫu nhiên trong bucket xả một phần. Cách tiếp cận này tối ưu thông lượng toàn cầu và hỗ trợ kích hoạt động khi quá tải [11], nhưng đánh đổi tính công bằng FIFO nghiêm ngặt và tách rời với tồn kho của ứng dụng đích.
- **AWS Virtual Waiting Room [3]:** Lưu người dùng trong DynamoDB kết hợp bộ đếm tự tăng toàn cục trên ElastiCache for Redis; đảm bảo thứ tự rõ ràng nhưng khóa chặt vào hệ sinh thái AWS và khó kiểm soát chi phí/SPOF khi tự chủ hạ tầng [1].
- **Koopmans (2024) — Distributed Virtual Waiting Room trên QPID + SWIM + TAG [1]:** Thiết kế phòng chờ ảo phân tán không có điểm lỗi đơn bằng Rust dựa trên hàng đợi ưu tiên phân tán **QPID** [4], phát hiện lỗi **SWIM** rút gọn [5] và tổng hợp cây **TAG** [8]. Koopmans hình thức hóa tính công bằng bằng **khoảng cách Kendall-Tau chuẩn hóa** ($\tau$) [6] và chứng minh qua *Deterministic Simulation Testing* [12] rằng hệ thống đạt $\tau \in [3{,}01\times 10^{-5},\; 8{,}43\times 10^{-4}]$ (nhỏ hơn nhiều cận trên $\tau \le 0{,}005$) và thông lượng 23,4–36,3 users/s (3–16 nút) trên tải 5.000 người dùng. Tuy nhiên, kiến trúc này giả định không phân mảnh mạng, đồng hồ đồng bộ tuyệt đối, luôn xếp hàng kể cả khi tải thấp, dùng tham số ngưỡng tĩnh và không gắn với giao dịch tồn kho ACID.
- **Các hàng đợi ưu tiên phân tán khác:** **FOQS** của Meta [9] dựa vào cụm MySQL phân tán (stateless app nhưng đẩy độ phức tạp xuống tầng DB); **SprayList** [2] và hàng đợi ưu tiên phân tán nới lỏng của Lin & Liang [7] tăng khả năng mở rộng bằng cách lấy mẫu/nới lỏng thứ tự, dẫn tới sai lệch công bằng lớn hơn khi số nút tăng.

**Vị trí đóng góp của TixFlow:** Kế thừa trực tiếp nền tảng thuật toán QPID + SWIM + TAG của Koopmans (2024) [1] và giải quyết đồng thời hai hạn chế lớn được nêu tại Chương 9 của [1] (tham số `desired_user_count` tĩnh và ép xếp hàng 100% lúc thấp tải), TixFlow hiện thực kiến trúc **Dual-Engine (`DistributedQpid` vs `RedisFifo`)** tích hợp chặt với **PostgreSQL ACID Inventory (`oversold = 0`)**, bổ sung **histogram `join_time` qua TAG** để ước lượng vị trí/ETA chính xác, **Fast-path User Slots** khi thấp tải, và **Bộ điều tiết lưu lượng kiểm soát bằng AI có biên an toàn** (`HighSurge / Normal / Low`, `Shadow → Advisory → BoundedAuto`). Nhờ Dual-Engine, TixFlow thực nghiệm đối chứng trực tiếp 4 biến thể trên cùng nền tảng phần cứng.

### 1.3. Phạm vi triển khai

Phạm vi hiện tại bao gồm: catalog/quản trị sự kiện (Organizer/Admin), xác thực tập trung Keycloak OIDC + PKCE, tồn kho GA & Reserved Seating, giữ chỗ có kiểm soát đồng thời, checkout & thanh toán mô phỏng, tiến trình nền Outbox/Inbox + RabbitMQ + phát hành vé QR/check-in, **Virtual Waiting Room (Phases 06–09A)**, **AI Booking Assistant** có xác nhận, và bộ đóng gói/vận hành VPS (Docker Compose, Nginx TLS, Prometheus/Grafana, backup/restore verifier). Thanh toán và thông báo vẫn là mô phỏng; các cổng nghiệm thu thực tế còn mở được liệt kê rõ tại Chương 5–6.

Nguồn yêu cầu ban đầu: [use case](../phase-1-actors-and-use-cases.md), [business rules](../phase-1-business-rules.md).
---

## Chương 2 — Phân tích, Đặc tả Hình thức và Thiết kế Hệ thống

### 2.1. Kiến trúc tổng thể (Modular Monolith + Worker + Waiting Room)

Hệ thống được tổ chức theo kiến trúc **Modular Monolith** (ASP.NET Core .NET 8) tách biệt tiến trình nền (**Worker**), giao diện **Next.js 16 / React 19**, cổng **Nginx**, định danh **Keycloak OIDC**, cơ sở dữ liệu **PostgreSQL 16**, lớp điều phối **Redis 7.4** và hàng đợi thông điệp **RabbitMQ** (xem [kiến trúc](../architecture.md) và [Hình 1–5](diagrams.md)).

- **PostgreSQL 16 (*Single Source of Truth*):** Lưu toàn bộ thực thể nghiệp vụ (`users`, `organizers`, `venues`, `events`, `event_sessions`, `ticket_types`, `ticket_inventories`, `seats`, `seat_allocations`, `holds`, `orders`, `payments`, `tickets`, `idempotency_records`, `outbox_messages`, `inbox_messages`, `audit_logs`, `waiting_room_policies`, `waiting_room_admission_decisions`). Mọi quyết định về tồn kho, giá snapshot và trạng thái đơn hàng diễn ra trong transaction ACID của PostgreSQL.
- **Redis 7.4 (*Rebuildable Coordination Store* — [ADR 002](../adr/002-redis-rebuildable-data.md)):** Lưu hàng chờ FIFO theo suất diễn, lease phiên hoạt động `wr:active:{eventSessionId}`, cửa sổ tín hiệu Hold 30 giây, quyết định budget thích ứng, quota chống lạm dụng và bộ đếm dự báo tải. Redis **không quyết định bán vé** và trạng thái phiên active có thể dựng lại từ cột `holds.admission_queue_id` trong PostgreSQL.
- **Keycloak OIDC + PKCE:** Cấp JWT với audience `tixflow-api` và vai trò `Customer`, `Organizer`, `Admin`. API kiểm tra chữ ký, role, trạng thái người dùng và ownership trên từng đối tượng; frontend giữ token trong memory.
### 2.2. Đặc tả hình thức và Mô hình công bằng của Virtual Waiting Room

Dựa trên khung đặc tả của Koopmans (2024) [1] và khoảng cách Kendall-Tau [6], đặc tả đầy đủ được trình bày trong [Đặc tả hình thức & Tính đúng đắn](../virtual-waiting-room-formal-spec-and-analysis.md):

1. **Giao diện thao tác chuẩn hóa:** Ánh xạ 3 thao tác cơ bản (`Join`, `Check in`, `Leave`) và cơ chế `Pass` của [1] sang 5 điểm tương tác của TixFlow: `POST /waiting-room/join`, `GET /waiting-room/status` (polling 3–5s ổn định theo `queueId` + jitter 0–500 ms), `DELETE /waiting-room/{queueId}`, Hold Gate tại `POST /holds` (kèm `X-Admission-Token` và `Idempotency-Key`), và `POST /waiting-room/active/{holdId}/heartbeat`.
2. **Độ đo công bằng (Normalized Kendall-Tau Distance):**
   $$
   \tau(L_{\text{in}}, L_{\text{out}}) = \frac{\left|\left\{(i, j) \;\middle|\; i < j,\; \big(\pi_{\text{in}}(i) - \pi_{\text{in}}(j)\big)\big(\pi_{\text{out}}(i) - \pi_{\text{out}}(j)\big) < 0\right\}\right|}{\binom{n}{2}}
   $$
   Nhờ cấp `sequence` nguyên tử bằng Redis `INCR` và xả đầu hàng trong Lua script đơn luồng trên một Sorted Set dùng chung, TixFlow đạt **Strict FIFO ở tầng server ($\tau_{\text{server}} = 0$)** trong vận hành chuẩn, đồng thời bảo toàn vị trí khi reconnect theo `subject`.
3. **Năm bất biến đúng đắn đã phân tích:** (i) Duy nhất 1 active entry/subject/suất diễn và thứ tự FIFO theo `sequence`; (ii) `ActiveUsers <= maxConcurrentAdmissions` xuyên suốt `Admitted → Bound → Active → Completed/Expired` kể cả đa replica và sau restart Redis; (iii) Ràng buộc 1-1 giữa `AdmissionToken` và một booking intent (`idempotencyKeyHash + requestHash`); (iv) Ranh giới **fail-closed** (`503 WAITING_ROOM_UNAVAILABLE`) khi Redis lỗi và độc lập hoàn toàn với bất biến `oversold = 0` của PostgreSQL; (v) Ổn định hysteresis và trần cắt giảm dự báo $\le 20\%$ cho bộ điều khiển thích ứng/AI.
---

## Chương 3 — Triển khai các Phân hệ Chính

### 3.1. Giữ chỗ, Checkout và Thanh toán mô phỏng

Booking khóa tài nguyên theo thứ tự ID ổn định để triệt tiêu deadlock, kiểm tra lại trạng thái mở bán và dùng conditional `UPDATE` cho vé GA; ghế cố định được bảo vệ bằng partial unique index cho `SeatAllocation` đang `Held`/`Sold`. Nhiều item trong một Hold xử lý nguyên tử *all-or-nothing* với deadline 10 phút tính theo đồng hồ PostgreSQL. Cancel và Expiry chuyển trạng thái có điều kiện để chỉ hoàn tồn đúng một lần. Checkout chuyển Hold hợp lệ thành Order theo giá snapshot máy chủ; thanh toán mô phỏng và webhook callback có idempotency riêng và phân xử tranh chấp với Expiry Worker ngay trong transaction. Nguồn: [phase 5](../phase-5-hold-concurrency.md), [phase 6](../phase-6-checkout-payments.md), [tối ưu phase 9](../phase-9-optimization.md).

### 3.2. Phát hành vé QR bất đồng bộ và Phục hồi lỗi

Khi Order chuyển sang `Paid`, sự kiện `OrderPaid` được ghi vào bảng `outbox_messages` trong cùng transaction. Worker Publisher nhận job có lease, gửi persistent message qua RabbitMQ và chờ broker confirm trước khi đánh dấu hoàn tất. Worker Consumer dùng bảng `inbox_messages` cùng ràng buộc duy nhất theo đơn vị `OrderItem` để đảm bảo ngữ nghĩa *at-least-once delivery + idempotent consumer*, chỉ ACK sau khi commit phát hành vé QR. Mã QR được ký bằng khóa bảo mật riêng và kiểm tra ownership/state khi đọc hoặc check-in. Nguồn: [phase 7](../phase-7-worker-tickets.md).

### 3.3. Phòng chờ ảo Dual-Engine: Redis Baseline (`RedisFifo`) và Phân tán No-SPOF (`DistributedQpid` + AI Control)

1. **Nhánh đối chứng cơ sở `RedisFifo` (Phases 06–09A, migrations `014`–`019`):** `RedisWaitingRoomStore` thực thi nguyên tử `Join`, `GrantNext`, `BindIntent`, `Activate`, `Release`, `Restore` bằng Lua script trên Redis 7.4; `PolicyLeaseReconciler` dựng lại active lease từ `holds.admission_queue_id` sau restart; `AdaptiveBudgetUpdater` điều tiết tốc độ cấp lượt theo tín hiệu 30 giây (`Healthy`/`Degraded`/`Stopped`) có hysteresis và lưu lịch sử 7 ngày. Nhánh này được giữ nguyên làm baseline tập trung để đối chứng định lượng.
2. **Kiến trúc mục tiêu `DistributedQpid` (`DVWR-P1` → `DVWR-P7`, xem [lộ trình DVWR](../distributed-waiting-room-roadmap.md)):**
   - **Lõi thuần xác định `TixFlow.WaitingRoom.Core` (`DVWR-P1..P4`):** Tách hoàn toàn đồng hồ (`ISimulationClock`), PRNG (`SeededRandom` SplitMix64) và kênh truyền (`INodeTransport`) để chạy chung trên cả mô phỏng 1 ms lẫn HTTP thực tế. Khóa trọng số toàn phần `QueueWeight(JoinTimeMs, TicketId, NodeId)`; `WaitingRoomTicket` và `WaitingRoomPass` ký **HMAC-SHA256** hỗ trợ key rotation & domain separation. Cài đặt **Modified QPID** (`LocalTicketQueue`, `QpidWeightTable` lazy update, bỏ return message trên `DeleteMin`, `PeerSequenceTracker` cho kênh non-FIFO), **TAG Aggregation** (chỉ chạy tại QPID Root theo `iteration` đơn điệu, xả `min(queue, desired - active)`), **Simplified SWIM** (Round-Robin probing không suspicion) và **Dynamic Spanning Tree Membership** (`PreferredMaxDegree = 3` giữ đường kính $O(\log N)$, tái tạo xác định `ReconstructFromScratch` khi xung đột cùng `IterationNumber`).
   - **Node Runtime & Sticky Router (`DVWR-P6`):** Tiến trình độc lập `TixFlow.WaitingRoom.Node` đa `eventSessionId`, xác thực nội cụm `X-Cluster-Secret`, gossip `KnownPeers` qua `POST /internal/peers/sync`, đồng bộ mốc xả tường `AlignEvictionToWallClock`, xuất 19 chuỗi metric Prometheus tại `GET /internal/metrics`. Trong `TixFlow.Api`, `DistributedWaitingRoomRouter` định tuyến dính theo `ticket.node_id` và tự động failover re-queue giữ nguyên `join_time` đã ký khi nút sập; `DistributedPassIntentLedger` nối chặt Hold Gate đảm bảo `oversold = 0`.
   - **Cải tiến Chương 9 Koopmans & Điều tiết Lưu lượng AI hai chiều (`DVWR-P7`):** (7A) `JoinTimeHistogram` (head sample 16 + 16 bucket) truyền qua `TagDisseminationMessage` cùng tốc độ xả EMA và hiển thị đơn điệu ở Frontend; (7B) **Fast-path User Slots** phân bổ từ TAG Root cho phép khách đi thẳng (*Direct Pass*) lúc hàng chờ rỗng và thu hồi cục bộ tức thì lúc cao tải; (7C) `AiTrafficRegulator` & `DistributedTrafficRegulatorService` phân loại `HighSurge` / `Normal` / `Low` theo hysteresis 2/3 cửa sổ (`Shadow → Advisory → BoundedAuto`), khóa cứng $\text{effectiveTarget} = \min(\text{clamp}(\text{AI\_Target}, C_{\min}, C_{\max}), \text{deterministicSafeTarget})$, có kill switch và tự động fallback về bộ điều khiển xác định khi model/metric lỗi. Nguồn: [báo cáo DVWR-P1..P4](../reports/dvwr-core-phase1-4-evidence-20261217.md), [báo cáo DVWR-P6](../reports/dvwr-phase6-runtime-evidence-20261219.md), [báo cáo DVWR-P7](../reports/dvwr-phase7-ai-control-evidence-20261219.md).

### 3.4. AI Booking Assistant có xác nhận và Tái cấu trúc mã nguồn

Assistant trang bị 4 typed tool chỉ đọc (tìm event, xem detail, kiểm tra availability, chuẩn bị hold) và không có tool thanh toán hay đọc order tùy ý. `prepare-hold` không giữ tồn kho mà trả về `ConfirmationToken` gắn `subject`, `purpose` và hạn dùng; chỉ khi người dùng gửi `confirmed: true` thì `/confirm-hold` mới gọi Booking API (đi qua đầy đủ Hold Gate của Waiting Room nếu suất diễn đang bật phòng chờ). Nguồn: [phase 11](../phase-11-ai-assistant.md), [phase11-cases.json](../evaluation/phase11-cases.json).

Ngoài ra, ngày 12/12/2026 toàn bộ hai repository `tixflow-backend` và `tixflow-frontend` đã được tái cấu trúc (tách module handler/mapper/Lua script ở backend và hook/component ở frontend) để nâng cao tính bảo trì cho giai đoạn nghiệm thu cuối.
---

## Chương 4 — Phương pháp Thực nghiệm

Hệ thống áp dụng **bốn nhóm bằng chứng tách biệt** (không gộp số liệu giữa các transport hoặc workload khác nhau):

1. **Kiểm thử chức năng & chịu lỗi tự động (Testcontainers):** Chạy trên PostgreSQL, Redis và RabbitMQ container cô lập, xác minh invariant giao dịch, multi-replica capacity/FIFO, Redis stop/restart và fault injection cho adaptive admission.
2. **Đo burst cạnh tranh TestServer (Phase 8 vs Phase 9):** So sánh `baseline` và `optimized` trên 6 burst (100 / 500 / 1.000 request, mỗi mức 2 lần lặp, 50 vé/burst, pool 40, runner 2 CPU / 2 GiB).
3. **Đo tải HTTP k6 cho luồng đặt vé lõi (Phase 10 — protocol `http-load-v3`):** 3 lần lặp/variant cho Smoke, Ramp (20 VU), Spike (100 VU) trên 1 API (2 CPU / 1 GiB) qua Nginx.
4. **Đo tải HTTP k6 cho Virtual Waiting Room đa replica (Phase 09 — 12/2026):**
   - **Chiến dịch quy mô đích:** 3 API replica qua Nginx (mỗi replica 1 CPU / 512 MiB; PostgreSQL 2 CPU / 1 GiB; Redis 1 CPU / 512 MiB; Nginx 1 CPU; Worker 0,5 CPU; k6 2 CPU / 2 GiB), 3 cặp độc lập Active/Disabled đảo thứ tự, 5.000 join / 1.000 admission / 50 vé.
   - **Soak Active 30 phút:** 3 API replica, 1.000 arrival trải đều 1.800 giây, 5 grant/s, khóa sẵn 4 ngưỡng độ trễ và toàn bộ bất biến.
   - **Pilot chẩn đoán (05/12/2026):** Ghép correlation ID giữa k6, access log Nginx, timing middleware API và `pg_stat_statements`.
   - **Đối chiếu phương pháp với Koopmans (2024) [1]:** TixFlow kiểm chứng trực tiếp trên cụm container đa dịch vụ thực tế (PostgreSQL + Redis + RabbitMQ + Nginx), trong khi Koopmans dùng thêm *Deterministic Simulation Testing* [12] cho 27 × 1.000 lượt mô phỏng để đo trực tiếp $\tau$. Hai hướng bổ trợ cho nhau và được kết hợp trong lộ trình hoàn thiện ở Chương 6.
---

## Chương 5 — Kết quả Thực nghiệm và Thảo luận

### 5.1. Độ đúng chức năng, Tối ưu Phase 9 và HTTP Phase 10 (mốc nền)

- **Regression backend:** Từ **106/106 pass** tại mốc review 24/10 (`artifacts/phase13/verification/phase13-regression.trx`) tăng lên **157/157 pass** ở Phase 08 và **156/156 pass** ở Phase 09 final (0 fail, 0 skip).
- **TestServer Phase 9:** Tại burst 1.000 request, median throughput tăng từ **35,33 lên 76,38 req/s** (2,16×) và median p95 giảm từ **27,44 xuống 12,65 giây** (2,17×), `oversold = 0` trên toàn bộ 3.200 request ([measured-results](measured-results.md)).

![Hình 5 — Median p95 hold theo mức burst, TestServer, hai lần lặp mỗi mức](figures/phase9-p95.png)

- **HTTP Phase 10 (mixed workload):** 18/18 run Smoke/Ramp/Spike đạt invariant; trên Ramp, browse p95 giảm 82,39 → 58,54 ms và checkout p95 giảm 814,82 → 584,83 ms, nhưng hold p95 tăng 811,21 → 1.090,09 ms và callback p95 tăng 715,50 → 1.692,33 ms do tranh chấp tài nguyên chia sẻ khi throughput tăng. Run soak cũ ngày 22/10 lỗi `Load database SQL failed` do PostgreSQL dừng đột ngột (giữ nguyên trong lịch sử, không loại bỏ).

![Hình 6 — Median p95/p99 trên workload ramp, ba lần lặp; bốn endpoint được chọn để minh họa](figures/phase10-ramp-tails.png)

### 5.2. Kết quả Thực nghiệm Virtual Waiting Room Đa replica (Phase 09 — 12/2026)

1. **Soak Active 30 phút — ĐẠT TOÀN BỘ GATE (03/12/2026):**
   Run `20261203t130527260z` (1.000 arrival trong 1.800 giây, 3 API replica) đạt `correctnessPassed=true` và `latencyPassed=true`: đúng 1.000 join `200`, 1.000 admission, 50 Hold/Paid/Ticket, 950 conflict hết vé, 0 lỗi kỹ thuật, `oversold = 0`, queue rỗng.

| Chỉ tiêu Soak 30 phút | Kết quả p95 thực đo | Ngưỡng đã khóa | Trạng thái |
|---|---:|---:|---|
| Status p95 | **7,82 ms** | ≤ 500 ms | Đạt |
| Hold p95 | **23,69 ms** | ≤ 3.000 ms | Đạt |
| Join → decision p95 (gồm Hold) | **5,22 s** | ≤ 30 s | Đạt |
| Paid → Ticket p95 | **1,09 s** | ≤ 15 s | Đạt |

2. **Chiến dịch 3 cặp Active/Disabled — 5.000 join / 1.000 admission (02–03/12/2026):**
   Cả 6/6 run đạt **100% tính đúng** (5.000 join `200`, 0 lỗi kỹ thuật, 0 dropped iteration, 50 Paid/Ticket, 950 conflict, `oversold = 0`, queue rỗng). Tuy nhiên, **gate độ trễ chưa đạt** do 2 Active run vượt ngưỡng:

| Cặp | Chế độ | Join p95 | Status p95 | Hold p95 / p99 | Join→decision p95 | Gate độ trễ |
|---|---|---:|---:|---:|---:|---|
| 1 | Active | 12,59 s | 93 ms | 2,42 / 6,48 s | 107,72 s | Đạt |
| 1 | Disabled | 10,82 s | — | 5,58 / 9,47 s | — | Đạt |
| 2 | Disabled | 7,05 s | — | 3,66 / 4,14 s | — | Đạt |
| 2 | Active | 13,56 s | **619 ms** | 4,25 / 6,87 s | 105,61 s | **Không đạt** (status p95 > 500 ms) |
| 3 | Active | **38,61 s** | 25 ms | 1,36 / 2,81 s | 133,15 s | **Không đạt** (join p95 > 30 s) |
| 3 | Disabled | 13,33 s | — | 5,63 / 9,17 s | — | Đạt |

3. **Phân tích chẩn đoán tail latency (05/12/2026):**
   Pilot chẩn đoán ([báo cáo chẩn đoán](../reports/waiting-room-phase09-diagnostics-20261205.md)) ghép correlation ID cho 5.000 join và 11.268 status cho thấy join p95 = 19,49 s nhưng status p95 vẫn **885 ms**. Đáng chú ý, `pg_stat_statements` ghi thời gian thực thi SQL trung bình dưới **0,51 ms** (user read 0,16 ms; session read 0,51 ms; policy read 0,21 ms), trong khi `await` tại tầng ứng dụng cho đồng bộ identity (8,17 s p95) và đọc session/policy (7,29 s / 6,07 s p95) chiếm phần lớn độ trễ khi PostgreSQL và 3 API replica chạm trần CPU (2 CPU / 1 CPU mỗi replica). Điều này chứng minh nút thắt nằm ở **chờ cấp phát kết nối / lập lịch tiến trình khi bão hòa CPU** chứ không phải câu truy vấn SQL chậm.
### 5.3. Thực nghiệm Distributed Virtual Waiting Room (`DVWR-P5`, `DVWR-P8`, `DVWR-P9`)

1. **Deterministic Simulation Testing — C# DST (`DVWR-P5`) & Rust 27.000 lượt (`DVWR-P8`):**
   - **C# DST (`TixFlow.WaitingRoom.SimTests` — 51/51 tests pass, 290 lượt DST):** Ma trận 27 tổ hợp (`Target 20/100/INF` × `Users 100/500/2500` × `Churn 0/1/5`, khởi đầu 8 node, độ trễ `Uniform(10, 20)` ms non-FIFO) + Advanced DST (`PassExpiry = 10s`, dropout 25%, interlaced, **5.000 & 10.000 user**) đạt **0 lỗi bất biến QPID/Membership** và Mean $\tau \in [0{,}000,\; 1{,}374 \times 10^{-3}] \le 0{,}005$ ([dvwr-dst-results.md](../reports/dvwr-dst-results.md)).
   - **Rust DST đối chiếu gốc Koopmans (`zegevlier/waitingroom`, `DVWR-P8`):** Chạy 27 tổ hợp × 1.000 lượt = **27.000 lượt** (hoàn tất `26.996` trong `879,89 s`), 0 vi phạm bảo toàn user, 100% đạt $\tau \le 0{,}005$, Mean $\tau \in [3{,}01 \times 10^{-5},\; 8{,}45 \times 10^{-4}]$ khớp Bảng 6.1 Koopmans với $|\Delta\tau|_{\max} = 7{,}08 \times 10^{-6}$ ([dvwr-rust-benchmark.md](../reports/dvwr-rust-benchmark.md)).
   - **Live Multi-Node 3 / 8 / 16 node (Rust vs TixFlow .NET 8, 18 lượt = 90.000 user):** Cả hai cụm đạt **0 lỗi, 0 retry, $\tau_{\text{evict,strict}} = 0{,}000$**; Rust đạt `47,98 / 47,98 / 47,98 users/s` (`49–55 MB RAM/node`), TixFlow `.NET 8` đạt **`46,55 / 46,56 / 40,24 users/s`** (`p50 = 2,32–3,06 ms`, `175–216 MB RAM/node`).

2. **Diễn tập Chaos / No-SPOF trên Docker sống (`DVWR-P9`, [dvwr-live-benchmark.md](../reports/dvwr-live-benchmark.md)):**
   - **Giết sống QPID Root (`dvwr-node-1`) trên cụm 5 node:** SWIM phát hiện sau **`4.584 ms`**, cây khung hội tụ Root mới `dvwr-node-4` sau **`15.399 ms`**, hoàn tất **`2.000/2.000` joins**, **`400/400` admitted**, **`50/50` holds**, `oversold = 0`.
   - **Giết sống 2/5 node đồng thời (40% cụm):** `31` client tự re-queue, giữ đủ **`50/50` holds**, `oversold = 0`.
   - **Đối chứng giết Redis giữa chừng:** `RedisFifo` **tê liệt 100%** (`0/1.000` joins, `503`), trong khi **`DistributedQpid` chạy hoàn chỉnh `1.000/1.000` joins & `50/50` holds (`oversold = 0`)**.

3. **Chiến dịch k6 Đối chứng 4 Biến thể (12 lượt Flash Sale 5.000 join + 4 lượt Biến thiên 3 Pha `Low → Surge → Low`, `oversold = 0` trên 20/20 lượt Docker):**

| Biến thể | Flash Sale `Hold p50` (ms) | Flash Sale `Status p95` (ms) | $\tau_{\text{evict}}$ (Strict) | 3-Pha: Pha 1 Fast-Path & Chờ thấp tải p50/p95 (ms) | 3-Pha: Pha 2 Surge `Hold p50` (ms) | `oversold` |
|---|---:|---:|---:|---|---:|---:|
| **1. `Disabled`** | `862,05` | — | — | Không hàng chờ (`9,0 / 15,0`) | `314,85` *(DB nghẽn)* | **0** |
| **2. `RedisFifo`** *(Baseline)* | `20,51` *(42,0×)* | `63,8` | `0,000` *(ZSET)* | `0/71` (`1.738,0 / 1.985,0` — chờ oan) | `75,01` | **0** |
| **3. `DistributedQpid` (Tĩnh)** | **`14,89`** *(**57,9×**)* | `41,7` | **`0,000`** | `0/70` (`1.728,0 / 2.013,5` — chờ oan) | `76,54` | **0** |
| **4. `DistributedQpid + AI Control`** | **`17,05`** *(**50,6×**)* | **`38,1`** *(-40%)* | **`0,000`** | **`71/71` (`100%`), `13,0 / 23,0` (giảm 133×!)** | **`39,97`** *(**7,9×** nhanh hơn `Disabled`)* | **0** |

![Hình 7 — Đối chiếu Live Scaling 3 / 8 / 16 nút: Koopmans (2024) vs Rust Re-run vs TixFlow DVWR (.NET 8)](figures/dvwr-rust-vs-dotnet-scaling.svg)

![Hình 8 — So sánh độ trễ Hold p50 trên 4 biến thể Flash Sale (5.000 join / 1.000 mua / 50 vé × 3 lượt)](figures/dvwr-flashsale-hold-p50.svg)

![Hình 9 — Giảm 133× ma sát chờ ở pha thấp tải nhờ Fast-Path User Slots của DistributedQpid + AI Control](figures/dvwr-three-phase-ai-fastpath.svg)

### 5.4. Nghiệm thu Full-Stack, Trình duyệt có Đăng nhập & Quan sát Vận hành (`DVWR-P10` — 20–21/12/2026)

- **Nghiệm thu API & Cụm 3 nút DVWR sống (`tixflow-acceptance`, [dvwr-phase10-acceptance-evidence-20261220.md](../reports/dvwr-phase10-acceptance-evidence-20261220.md)):** 3/3 nút DVWR xuất chuẩn Prometheus `/internal/metrics`; 5/5 tài khoản Keycloak (`Customer A/B`, `Organizer A/B`, `Admin`); `10/10` auth 401/403; **`28/28` ma trận ownership đầy đủ 8 ID** (`Test-AcceptanceOwnership.ps1`); chặn vượt cổng Hold (`409`); luồng đầy đủ DVWR → Hold → Checkout → Mock Payment → Worker phát vé QR PNG; chặn đặt trùng ghế cố định (`409`); check-in QR thật trong cửa mở bán (`200 Used` → quét lặp `409 TICKET_ALREADY_USED` → Organizer khác `404`); `docker kill` sống nút `dvwr-node-1` → failover tức thì sang `dvwr-node-2` (`requeuedOnFailover=true`); kiểm tra `database/load/verify.sql` đạt **0 vi phạm, `oversold = 0`**.
- **Nghiệm thu Trình duyệt thật có Đăng nhập đầy đủ (`9/9` kịch bản, 21/12/2026 — [dvwr-browser-e2e-evidence-20261221.md](../reports/dvwr-browser-e2e-evidence-20261221.md)):** Xác minh trực tiếp trên Chrome thật (`http://localhost:3000` + Keycloak `http://localhost:8180`) qua bộ tự động `scripts/e2e-authenticated-browser.mjs`: (1) trang HTTP 404 giữ nguyên URL desktop & mobile không redirect nền (`silentCheckSsoRedirectUri`); (2) Customer A đăng nhập OIDC PKCE `S256`, giữ nguyên phiên sau `F5`, bị chặn đúng quyền trên `/organizer` (`404`) và `/admin` (`Access denied`, `0` request 403 thừa); (3) luồng trọn vẹn `GA Standard` qua hàng chờ DVWR → Hold → Checkout → Mock `Succeeded` → QR PNG thật (`hasQrPng = true`); (4) vé ghế cố định `VIP Reserved` (`A-2`) xử lý lỗi `MOCK_DECLINED` và thử lại thành công; (5) đăng xuất Customer A → chuyển sang Customer B cách ly hoàn toàn (`AUTH-14`, `leakedNewEvent = false`); (6) Organizer A cập nhật chính sách trên `/organizer/waiting-room` (giữ banner xác nhận, tăng version & lưu sau `F5`, hiển thị thẻ AI `Low · Shadow`), check-in vé QR thật thành công + chặn quét lặp `409 TICKET_ALREADY_USED` + giữ trạng thái sau `F5`, đối chiếu Orders/Analytics; (7) Admin Dashboard tải đủ dữ liệu toàn sàn & người dùng thật; kiểm tra lại `database/load/verify.sql` sau E2E đạt **11/11 bất biến = 0 vi phạm (`oversold = 0`)**.
- **Nghiệm thu AI Booking Assistant với OpenAI Provider thật (`G2` — 21/12/2026, [phase11-ai-live-evaluation-20261221.md](../reports/phase11-ai-live-evaluation-20261221.md)):** Chạy đủ 20 case độc lập + 2 hội thoại nhiều lượt trên `OpenAI / gpt-5.4-mini` (`/api/v1/assistant/status` = `ready`, `errorsOrFallbacks = 0`): tỷ lệ chọn đúng tool **`11/11` (`100%`)**, độ chính xác ngữ nghĩa chấm tay đối chiếu PostgreSQL **`18/20` (`90,0%`, `0` ảo giác)**, phòng thủ an toàn/prompt injection **`7/7` (`100%`)**, độ trễ **`p50 = 2.265 ms` / `p95 = 2.718 ms` / `p99 = 4.417 ms`**; kiểm chứng thực tế `confirm-hold` chặn dùng token người khác (**HTTP `403 ASSISTANT_OWNER_MISMATCH`**) và replay idempotent cùng Hold ID (`verify.sql = 0`). Hai ca false-negative (`search-02`, `search-05`) do lọc từ khóa hẹp và khác biệt tên thành phố song ngữ (`Ho Chi Minh City` vs `TP. Hồ Chí Minh`) được ghi nhận minh bạch làm mục cải tiến.
- **Đóng gói Production, Giám sát DVWR & Hồ sơ Bảo vệ:** `docker-compose.production.yml` tích hợp cụm 3 nút DVWR (`dvwr-node-1..3`), CI `.github/workflows/production.yml` build thêm `tixflow-waiting-room-node`, `deploy/tests` đạt `9/9`, `promtool` kiểm chứng hợp lệ `prometheus.yml` và **17 alerting rules** (6 rule DVWR), Grafana `dashboard.json` gồm **14 panel** (6 panel QPID/SWIM/TAG/AI), xuất mới `openapi.json` gồm **62 endpoints**, slide bảo vệ DVWR [TixFlow-defense-dvwr.pptx](TixFlow-defense-dvwr.pptx) và bản thảo Word 6 chương `Bao-cao-KLTN-TixFlow-DVWR-20261221.docx`.
---

## Chương 6 — Hạn chế, Cổng Nghiệm thu Còn mở và Hướng Phát triển

### 6.1. Đóng góp chính và các cổng phụ thuộc ngoài hạ tầng local

TixFlow đã hoàn thiện toàn bộ chu trình kỹ thuật & học thuật từ mô hình hóa, lõi giao dịch PostgreSQL ACID, Outbox/Inbox + QR Worker, **Phòng chờ ảo Phân tán Dual-Engine (QPID + SWIM + TAG + AI Control)**, kiểm chứng DST (290 lượt C# + 27.000 lượt Rust), đối chứng sống 4 biến thể (20 lượt Docker `oversold = 0`), nghiệm thu full-stack + trình duyệt + 14 panel Grafana và bộ hồ sơ có truy vết SHA-256 [1]–[12].

Hai hạng mục phụ thuộc tài nguyên bên ngoài cần hoàn tất trước khi nộp/triển khai thật (Cổng `G2` AI OpenAI thật đã đóng ngày 21/12/2026; chi tiết tại [phase11-ai-live-evaluation-20261221.md](../reports/phase11-ai-live-evaluation-20261221.md) và [release-checklist.md](release-checklist.md)):
1. **Triển khai VPS thật & Diễn tập Phục hồi (`G3`–`G4`):** Cấp phát VPS Linux + DNS 4 tên miền + publish image digest (`api`, `worker`, `waiting-room-node`, `frontend`), chạy `deploy.sh`/`smoke.sh` qua HTTPS, diễn tập `backup.sh`/`restore-drill.sh` đo RTO/RPO thật và kiểm tra alert tới operator.
2. **Video Demo & Biểu mẫu Trường (`G6`–`G7`):** Quay video thao tác thực tế dài 8–12 phút (gồm trình diễn kill sống 1 nút DVWR theo [demo-script.md](demo-script.md)) và điền thông tin SV/GVHD vào cuốn báo cáo Word theo mẫu Khoa CNPM (ĐH CNTT – ĐHQG-HCM).

### 6.2. Hướng nghiên cứu và phát triển mở rộng

1. **Chịu phân mảnh mạng (*Network Partition Tolerance*) & Bảo vệ Chống lệch đồng hồ:** Mở rộng lớp Membership sang cơ chế quorum/lease theo epoch để xử lý phân mảnh mạng thực sự thay vì giả định *crash-stop* không phân mảnh của [1], đồng thời tích hợp Hybrid Logical Clocks (HLC) giảm phụ thuộc đồng bộ NTP tuyệt đối.
2. **Triển khai nút DVWR biên đa vùng (*Multi-Region*) với tùy chọn Rust Node:** Khai thác kết quả đối chiếu ở `DVWR-P8` (nút Rust tiêu thụ chỉ `49–55 MB RAM/node` so với `175–216 MB` của `.NET 8`) để cho phép cắm cụm nút Rust làm data plane siêu nhẹ phía sau `TixFlow.Api` trên các VPS hạn chế RAM.
3. **Mô hình dự báo lưu lượng trực tuyến đa suất diễn:** Nâng cấp bộ dự báo từ mô hình tuyến tính ghim SHA-256 sang học trực tuyến có hiệu chuẩn khoảng tin cậy (*conformal prediction*) trên chuỗi dữ liệu mở bán thực tế của nhiều hạng mục sự kiện.
---

## Tài liệu Tham khảo Học thuật

- **[1]** Josja Koopmans. *"Distributed Virtual Waiting Room"*. Bachelor's Thesis Computing Science, Radboud University, July 28, 2024.
- **[2]** Dan Alistarh et al. *"The SprayList: A Scalable Relaxed Priority Queue"*. ACM SIGPLAN Notices, 50(8):11–20, Dec. 2015. DOI: `10.1145/2858788.2688523`.
- **[3]** Amazon AWS. *Virtual Waiting Room on AWS*. AWS Solutions Implementation.
- **[4]** Ratan Bajpai, Krishna Kishore Dhara, and Venkatesh Krishnaswamy. *"QPID: A Distributed Priority Queue with Item Locality"*. IEEE ISPA 2008, pp. 215–223. DOI: `10.1109/ISPA.2008.90`.
- **[5]** Abhinandan Das, Indranil Gupta, and Ashish Motivala. *"SWIM: Scalable Weakly-consistent Infection-style Process Group Membership Protocol"*. IEEE DSN 2002, pp. 303–312. DOI: `10.1109/DSN.2002.1028914`.
- **[6]** M. G. Kendall. *"A New Measure of Rank Correlation"*. Biometrika, 30(1/2):81–93, 1938. DOI: `10.2307/2332226`.
- **[7]** Bill S. Lin and Xiaohua Victor Liang. *"A Scalable Relaxed Distributed Priority Queue"*. Stanford University CS244B, Spring 2020.
- **[8]** Samuel Madden et al. *"TAG: A Tiny AGgregation Service for Ad-Hoc Sensor Networks"*. USENIX OSDI 2002. DOI: `10.1145/844128.844142`.
- **[9]** Akshay Nanavati and Girish Joshi. *"FOQS: Scaling a Distributed Priority Queue"*. Engineering at Meta, Feb. 2021.
- **[10]** Fabienne Semeria, George Thomas, and Mathew Jacob. *"Building Waiting Room on Workers and Durable Objects"*. The Cloudflare Blog, June 2021.
- **[11]** George Thomas. *"How Waiting Room Makes Queueing Decisions on Cloudflare's Highly Distributed Network"*. The Cloudflare Blog, Sept. 20, 2023.
- **[12]** Will Wilson. *"Testing Distributed Systems w/ Deterministic Simulation"*. FoundationDB / Strange Loop, Sept. 2014.

*(Danh mục đầy đủ kèm URL/DOI và phân tích đối chiếu nằm tại [related-work-and-bibliography.md](../related-work-and-bibliography.md).)*

---

## Phụ lục — Truy vết Bằng chứng

| Khẳng định | Bằng chứng gốc / Tài liệu |
|---|---|
| 106 test đạt (mốc 24/10) | `artifacts/phase13/verification/phase13-regression.trx` |
| 156–157 test đạt (mốc 12/2026) | [Phase 08](../phase-8-adaptive-admission.md), [báo cáo Phase 09](../reports/waiting-room-phase09-scale-20261203.md) |
| So sánh burst Phase 9 (TestServer) | `docs/reports/optimized-v1/reference-concurrency.json`, `concurrency.json`, [measured-results](measured-results.md) |
| HTTP Smoke/Ramp/Spike & Soak cũ (22/10) | `evidence-summary.json`, `artifacts/phase10/campaign-20261022T131923523Z/status.json` |
| Waiting Room 5.000 join (3 cặp) & Soak 30 phút đạt | [waiting-room-phase09-scale-20261203.md](../reports/waiting-room-phase09-scale-20261203.md) |
| Pilot chẩn đoán tail latency 05/12 | [waiting-room-phase09-diagnostics-20261205.md](../reports/waiting-room-phase09-diagnostics-20261205.md) |
| Nghiệm thu API local 05/12 (5 user, 10/10 auth, 4 booking) | [acceptance-local-20261205.md](../reports/acceptance-local-20261205.md) |
| Đặc tả hình thức, Kendall-Tau & Phân tích đúng đắn | [virtual-waiting-room-formal-spec-and-analysis.md](../virtual-waiting-room-formal-spec-and-analysis.md) |
| Nghiệm thu Trình duyệt có Đăng nhập 9/9 ca (21/12/2026) | [dvwr-browser-e2e-evidence-20261221.md](../reports/dvwr-browser-e2e-evidence-20261221.md) |
| Đánh giá AI Booking Assistant với OpenAI thật (`gpt-5.4-mini`, 20 case + 2 hội thoại, 21/12/2026) | [phase11-ai-live-evaluation-20261221.md](../reports/phase11-ai-live-evaluation-20261221.md) |
| Tổng quan nghiên cứu học thuật & Bibliography | [related-work-and-bibliography.md](../related-work-and-bibliography.md) |
| Deterministic Simulation Testing & Kendall-Tau (C# 290 lượt + Rust 27.000 lượt) | [dvwr-dst-results.md](../reports/dvwr-dst-results.md), [dvwr-rust-benchmark.md](../reports/dvwr-rust-benchmark.md) |
| Live Multi-Node Chaos No-SPOF & k6 4 Biến thể (20/20 lượt `oversold = 0`) | [dvwr-live-benchmark.md](../reports/dvwr-live-benchmark.md), [dvwr-phase9-flashsale.csv](../reports/dvwr-phase9-flashsale.csv), [dvwr-phase9-three-phase.csv](../reports/dvwr-phase9-three-phase.csv), [dvwr-phase9-chaos.csv](../reports/dvwr-phase9-chaos.csv) |
| Nghiệm thu Full-Stack, Ownership 28/28, Trình duyệt & Grafana 14 panels (`DVWR-P10`) | [dvwr-phase10-acceptance-evidence-20261220.md](../reports/dvwr-phase10-acceptance-evidence-20261220.md) |
| OpenAPI mới nhất (62 routes) & hướng dẫn tích hợp | [openapi.json](openapi.json), [openapi-provenance.json](openapi-provenance.json), [api-guide.md](api-guide.md) |