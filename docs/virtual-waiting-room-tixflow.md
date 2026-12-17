# Virtual Waiting Room trong TixFlow

- **Cập nhật lần cuối:** 17/12/2026 *(bổ sung định hướng chuyển dịch sang Distributed Virtual Waiting Room QPID + SWIM + TAG theo lộ trình `DVWR-P1` → `DVWR-P10`, gồm pha benchmark kiểm chứng số liệu nhanh bằng Rust; giữ nhánh Redis Lua FIFO Phase 06–09A làm Baseline Comparator)*.
- **Tài liệu bổ trợ:** [Lộ trình DVWR mới (`DVWR-P1..P10`)](distributed-waiting-room-roadmap.md) · [Đặc tả hình thức, Kendall-Tau & Tính đúng đắn](virtual-waiting-room-formal-spec-and-analysis.md) · [Tổng quan nghiên cứu & Tài liệu tham khảo](related-work-and-bibliography.md) · [Kế hoạch hoàn thiện WR](virtual-waiting-room-completion-plan.md).

> **Định hướng Dual-Engine (17/12/2026):** Kiến trúc mô tả bên dưới (Mục 1–8) phản ánh **nhánh `RedisFifo` đã hoàn thành và đóng băng làm đối chứng cơ sở (*Baseline*)**. Hướng xây dựng mục tiêu mới (**nhánh `DistributedQpid`** không SPOF trên **QPID + SWIM + TAG + Dynamic Spanning Tree Membership**, cấu trúc `Ticket`/`Pass` ký mật mã, kiểm chứng 1ms DST, AI điều tiết cao/thấp tải, benchmark kiểm chứng nhanh bằng **Rust** `zegevlier/waitingroom` và cụm 3/8/16 node) được đặc tả chi tiết theo 10 giai đoạn tại [distributed-waiting-room-roadmap.md](distributed-waiting-room-roadmap.md). Hai nhánh cùng đi qua lớp Interface của `TixFlow.Api` (`WaitingRoom:Engine = DistributedQpid | RedisFifo`) và cùng gắn với Hold Gate + PostgreSQL ACID (`oversold = 0`).

Tài liệu này đối chiếu kiến trúc và yêu cầu ban đầu trong [bản Word](virtual-waiting-room-tixflow.docx) với phần đã triển khai thực tế trong backend và frontend. TixFlow dùng hàng chờ theo từng suất diễn (`eventSessionId`) để điều tiết **tốc độ cấp quyền** và **số phiên mua vé đang hoạt động đồng thời (`ActiveUsers <= maxConcurrentAdmissions`)**. Vào phòng chờ hoặc nhận `AdmissionToken` không giữ sẵn vé; PostgreSQL vẫn quyết định tồn kho và kết quả đặt chỗ (`oversold = 0`).

---

## 1. Phạm vi và chế độ chính sách

Mỗi `eventSessionId` có một `WaitingRoomPolicy` lưu trong PostgreSQL với trạng thái `Disabled`, `Active`, `Paused` hoặc `Closed` (mặc định `Disabled`), cùng `MaxGrantsPerSecond` (`1..1000`), `MaxConcurrentAdmissions` (`1..100000`, mặc định `500`), `AdaptiveEnabled` (mặc định `false`) và `Version` để kiểm soát concurrency + audit.

- Khi `Active`, các API replica cùng đọc hàng chờ trên Redis và cấp grant theo ngân sách chung (tĩnh hoặc thích ứng) và giới hạn slot hoạt động.
- `Paused` dừng cấp lượt mới nhưng vẫn giữ cổng kiểm soát tại Hold.
- `Closed` dừng nhận khách mới vào hàng chờ.
- Khi `Disabled`, khách đi thẳng tới luồng tạo Hold thông thường.

Hold Gate áp dụng tại `POST /api/v1/holds` (qua header `X-Admission-Token`) và đường xác nhận tạo Hold của AI Assistant (`/api/v1/assistant/confirm-hold`). Xem catalog công khai không bị chặn bởi phòng chờ.

Mã tham chiếu: [WaitingRoomPolicy](../src/TixFlow.Domain/WaitingRoom/WaitingRoomPolicy.cs), [WaitingRoomModule](../src/TixFlow.Api/Modules/WaitingRoom/WaitingRoomModule.cs), [WaitingRoomManagementModule](../src/TixFlow.Api/Modules/WaitingRoom/WaitingRoomManagementModule.cs), [BookingModule](../src/TixFlow.Api/Modules/Booking/BookingModule.cs).
---

## 2. FIFO, Tính công bằng và Trạng thái dùng chung

Redis cấp `sequence` tăng đơn điệu bằng `INCR` phía server; entry lưu trong Sorted Set theo `sequence`. Lua script `GrantNext` lấy phần tử đầu còn hiệu lực và chuyển sang `Admitted`, đảm bảo **Strict FIFO ở tầng server ($\tau_{\text{server}} = 0$)** — đối chiếu chi tiết với mô hình Relaxed FIFO ($\tau \le 0{,}005$) của Koopmans (2024) tại [Đặc tả hình thức & Tính đúng đắn](virtual-waiting-room-formal-spec-and-analysis.md).

Cùng một `subject` gọi `join` lại khi entry còn hiệu lực sẽ nhận lại đúng `queueId` và giữ nguyên vị trí FIFO. Các API replica dùng chung Redis và cùng ngân sách/capacity; Redis không phải nguồn sự thật về số vé ([ADR 002](adr/002-redis-rebuildable-data.md)).

Mã tham chiếu: [RedisWaitingRoomStore](../src/TixFlow.Infrastructure/WaitingRoom/RedisWaitingRoomStore.cs), [WaitingRoomController](../src/TixFlow.Api/Modules/WaitingRoom/WaitingRoomController.cs), [PolicyLeaseReconciler](../src/TixFlow.Api/Modules/WaitingRoom/PolicyLeaseReconciler.cs).
---

## 3. Vòng đời Entry, Grant và Phiên hoạt động (Active Session — Phase 07)

Migration `016_waiting_room_admission_capacity.sql` và `017_waiting_room_active_holds.sql` mở rộng giới hạn sức chứa xuyên suốt hành trình giữ vé và thanh toán:

| Trạng thái | Thời hạn / Quy tắc | Mô tả chuyển tiếp |
|---|---|---|
| `Waiting` | TTL 5 phút (gia hạn khi gọi `status`/`join`) | Đang xếp hàng trong Sorted Set theo `sequence`. |
| `Admitted` | TTL 2 phút | Đã được cấp `GrantId` và `AdmissionToken` (ASP.NET Data Protection), chiếm 1 slot trong `wr:active:{eventSessionId}`. |
| `Bound` | TTL 60 giây | Đã qua Hold Gate và ràng buộc 1-1 với `(idempotencyKeyHash, requestHash)` trong lúc transaction tạo Hold đang chạy; retry cùng key/hash được phát lại, khác intent bị từ chối. |
| `Active` | Đúng `holds.expires_at_utc` | Hold đã commit trong PostgreSQL (lưu `holds.admission_queue_id`); giữ nguyên slot qua checkout và payment. `POST /api/v1/waiting-room/active/{holdId}/heartbeat` xác nhận trạng thái/deadline cố định, **không gia hạn Hold**. |
| `Completed` / `Expired` / `Abandoned` / `Rejected` | Giải phóng slot | Lua script đối chiếu đúng `holdId` trước khi giải phóng; `PolicyLeaseReconciler` dựng lại các lease đang active từ PostgreSQL trước khi cấp grant sau restart Redis. |

Chi tiết và kết quả kiểm thử (22/22 test Active Session & 145/145 regression pass): [Phase 07](phase-7-waiting-room-active-session.md).
---

## 4. Điều tiết thích ứng, Chống lạm dụng (Phase 08) và Dự báo AI (Phase 09A)

- **Admission thích ứng (Phase 08 — migration `018`, `019`):** Khi `adaptiveEnabled = true`, các replica ghi tín hiệu Hold vào cửa sổ 30 giây chung trên Redis (p95 bucket, tỷ lệ 429/5xx) kết hợp DB probe và `processing_metrics` của Worker/RabbitMQ. Quyết định budget chung có hysteresis (`Stopped` → budget `0` ngay; `Degraded` → giảm 50%; phục hồi cần 3 cửa sổ `Healthy` liên tiếp, tăng tối đa 10%/cửa sổ; quyết định cũ >15 giây ngừng cấp lượt). Lịch sử quyết định lưu PostgreSQL (giữ 7 ngày, dọn mỗi giờ) và truy vấn qua `GET /api/v1/management/event-sessions/{sessionId}/waiting-room-policy/decisions`. Chi tiết: [Phase 08](phase-8-adaptive-admission.md).
- **Chống lạm dụng:** Quota Redis mặc định 60 join/phút/subject, 1.000 join/phút/IP, 120 status/phút/subject; hỗ trợ **Cloudflare Turnstile** tùy chọn (mặc định tắt) kích hoạt khi >80 subject/IP/phút, xác minh server-side và render widget trên checkout/trợ lý. Hold Gate từ chối mọi yêu cầu không có token hợp lệ và **fail-closed** (`503 WAITING_ROOM_UNAVAILABLE`) khi Redis không sẵn sàng.
- **AI dự báo tải (Phase 09A — mặc định tắt):** Đã triển khai bộ đếm tải join/status/Hold 60 giây, đường `Shadow` log mỗi 30 giây, script huấn luyện/đánh giá ridge regression có pin SHA-256 (`Train-WaitingRoomForecast.mjs`, `Evaluate-WaitingRoomForecast.mjs`), metric `Advisory` và đường `BoundedAuto` giới hạn giảm tối đa 20% trên allowlist canary 1–10 suất diễn khi `Healthy`. Chưa có model nghiệm thu hoặc canary production. Chi tiết: [Đặc tả AI dự báo tải](ai-predictive-admission-spec.md).
---

## 5. Cập nhật trạng thái cho Client

TixFlow dùng cơ chế polling ổn định: `WaitingRoomHttpHelpers.PollAfterMs(queueId)` trả khoảng 3.000–5.000 ms cố định theo `queueId`, frontend và k6 cộng thêm jitter 0–500 ms để phân tán bão request. `GET /api/v1/waiting-room/status` trả `positionEstimate` (theo `ZRANK` của Sorted Set), trạng thái và `admissionToken` khi đến lượt. Hệ thống không dùng WebSocket/SignalR/Redis Pub/Sub cho đường này.

---

## 6. Bằng chứng Kiểm thử & Hiệu năng (tới 12/2026)

1. **Kiểm thử tích hợp & chịu lỗi (Testcontainers PostgreSQL + Redis + RabbitMQ):**
   - Toàn bộ regression backend `Category!=Baseline`: **156–157/157 test pass** (Phase 08: 157/157; Phase 09 final: 156/156), kiểm chứng nhiều API replica dùng chung capacity/FIFO, Redis stop/restart phục hồi FIFO & active lease, đổi controller replica, fault injection broker/5xx/stale decision và fail-closed.
2. **Chiến dịch tải 3 API replica — 5.000 join / 1.000 admission (02–03/12/2026):**
   - 3 cặp Active/Disabled độc lập đạt **100% tính đúng** (5.000 join `200`, 0 lỗi kỹ thuật, 0 dropped iteration, 50 Hold/Paid/Ticket, 950 conflict hết vé, `oversold = 0`, queue rỗng).
   - **Cổng độ trễ chưa đạt:** Active cặp 2 có status p95 **619 ms** (>500 ms) và Active cặp 3 có join p95 **38,61 s** (>30 s). Pilot chẩn đoán 05/12 ghép correlation ID cho 5.000 join và 11.268 status cho thấy join p95 19,49 s nhưng status p95 vẫn **885 ms**, điểm chờ tập trung ở đồng bộ identity và đọc DB dù SQL trung bình <1 ms. Xem [báo cáo quy mô đích](reports/waiting-room-phase09-scale-20261203.md) và [báo cáo chẩn đoán 05/12](reports/waiting-room-phase09-diagnostics-20261205.md).
3. **Soak Active 30 phút (03/12/2026):**
   - **Đạt cả tính đúng lẫn độ trễ:** 1.000 arrival trải đều 1.800 giây, 50 Hold/Paid/Ticket, 950 conflict, 0 lỗi; status p95 **7,82 ms** (≤500 ms), Hold p95 **23,69 ms** (≤3.000 ms), join→decision p95 **5,22 s** (≤30 s), Paid→Ticket p95 **1,09 s** (≤15 s).
---

## 7. Cổng còn mở trước khi bật Production

1. Điều tra dứt điểm nguyên nhân chờ connection/scheduling trong pilot chẩn đoán 05/12 và chạy lại 3 cặp 5.000 join đạt 100% gate độ trễ.
2. Diễn tập đứt mạng thực tế, Redis failover, PostgreSQL suy giảm và rollout/rollback trên môi trường VPS (Phase 11).
3. Bổ sung tính chỉ số công bằng **Kendall-Tau ($\tau$)** end-to-end trên raw k6 và nghiệm thu browser E2E với tài khoản Keycloak thật.
---

## 8. Cải tiến bổ sung theo luận văn Koopmans (2024) — 14/12/2026

- **Độ đo Kendall-Tau ($\tau$):** Thư viện `KendallTauFairness` ($O(n\log n)$) và CLI `scripts/Measure-WaitingRoomFairness.mjs` (5/5 test pass) sẵn sàng đánh giá trực tiếp độ lệch FIFO trên raw k6 theo ngưỡng $\tau \le 0{,}005$.
- **ETA & Vị trí chờ đơn điệu:** API `join`/`status` bổ sung trường tùy chọn `estimatedWaitSeconds` tính theo tốc độ cấp lượt hiệu dụng (không phát sinh thêm query DB nhờ `WaitingRoomSaleStateCache`); giao diện frontend giữ vị trí hiển thị đơn điệu qua `previous_position_estimate`.
- **Deterministic Simulation Testing:** Bộ mô phỏng xác định `WaitingRoomDeterministicSimulationTests` + `WaitingRoomFairnessAndEstimatesTests` đạt **33/33 pass** (quét lưới 100/500/2.500 user × 0/1/5 replica churn, Redis outage fail-closed + reconcile lease, hysteresis và `BoundedAuto`).