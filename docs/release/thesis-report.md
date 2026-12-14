# TixFlow — Thiết kế, Triển khai và Thực nghiệm Hệ thống Đặt vé Trực tuyến có Kiểm soát Đồng thời và Hàng chờ Ảo

- **Bản thảo kỹ thuật & học thuật phục vụ Khóa luận Tốt nghiệp** · Cập nhật: **14/12/2026** *(mở rộng từ mốc bàn giao review 24/10/2026 với toàn bộ triển khai Virtual Waiting Room Phase 06–09A, nền tảng học thuật & trích dẫn chuẩn đối chiếu từ Koopmans 2024, và kết quả thực nghiệm tháng 12/2026)*.
- **Ghi chú trung thực phạm vi:** Tài liệu tổng hợp đầy đủ mã nguồn, đặc tả hình thức, nghiên cứu liên quan và bằng chứng đo thực tế trong repository. Các cổng chưa đóng (browser E2E đầy đủ, 2 tail latency miss ở tải 5.000 join, đánh giá AI provider thật và triển khai VPS thật) được giữ nguyên trung thực ở Chương 5–6; không trình bày setup VPS hay kết quả local như SLA production. Tác giả chỉ cần điền bìa/thông tin sinh viên – giảng viên hướng dẫn theo mẫu Khoa Công nghệ Phần mềm (ĐH CNTT – ĐHQG-HCM) trước khi nộp.

---

## Tóm tắt

TixFlow triển khai hệ thống đặt vé sự kiện trực tuyến đa suất diễn hỗ trợ hai dạng tồn kho: vé theo số lượng (*General Admission — GA*) và vé chọn ghế cố định (*Reserved Seating*). Bài toán cốt lõi là bảo toàn tính bất biến tồn kho (`oversold = 0`) và tính công bằng khi hàng nghìn yêu cầu truy cập đồng thời tại thời điểm mở bán cao điểm (*flash sale*), song song với các tình huống retry mất kết nối, xung đột giữa webhook thanh toán với tiến trình nền quét hết hạn, và phát hành vé QR bất đồng bộ.

Kiến trúc TixFlow kết hợp bốn lớp phối hợp chặt chẽ: (1) **Phòng chờ ảo & Điều phối lượt (*Virtual Waiting Room & Admission Control*)** trên Redis 7.4 bằng Lua script nguyên tử đảm bảo thứ tự Strict FIFO ($\tau_{\text{server}} = 0$), giới hạn sức chứa phiên đang hoạt động xuyên suốt `Admitted → Bound → Active → Completed/Expired`, bộ điều tiết thích ứng có hysteresis (Phase 08) và khung dự báo tải có biên an toàn (`BoundedAuto`, Phase 09A); (2) **Lõi giao dịch đặt vé trên PostgreSQL 16** (*Single Source of Truth*) dùng khóa thứ tự định danh chống deadlock, conditional update, partial unique index và Idempotency Ledger; (3) **Worker bất đồng bộ với Transactional Outbox / Consumer Inbox** qua RabbitMQ để phát hành vé QR bảo mật và hoàn tồn đúng một lần; và (4) **AI Booking Assistant** dùng 4 typed tool chỉ đọc kèm cổng xác nhận (*Confirmation Token*) gắn với người dùng.

Về kiểm chứng, bộ regression backend đạt **106/106** ở mốc review Phase 13 (24/10/2026) và mở rộng lên **156–157/157 test pass** ở tháng 12/2026 (bao gồm kiểm thử đa replica, Redis restart và fault injection cho Waiting Room). Thực nghiệm TestServer Phase 9 giảm median p95 ở burst 1.000 request từ **27,44 giây xuống 12,65 giây** (nhanh gấp 2,17×, `oversold = 0`). Thực nghiệm HTTP k6 Phase 09 với 3 API replica cho thấy **Soak Active 30 phút đạt toàn bộ cổng** (status p95 7,82 ms, Hold p95 23,69 ms, `oversold = 0`), và 6/6 run quy mô đích 5.000 join / 1.000 admission đạt 100% tính đúng nhưng còn **2 run vượt cổng độ trễ** (status p95 619 ms > 500 ms; join p95 38,61 s > 30 s) đang được chẩn đoán tiếp. Các bằng chứng local và hạn chế còn mở được trình bày minh bạch cùng truy vết SHA-256.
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

**Vị trí đóng góp của TixFlow:** Thay vì thay thế hạ tầng mạng biên toàn cầu như Cloudflare hoặc hàng đợi thuần in-memory trên cây khung như QPID, TixFlow giải quyết bài toán **hệ thống đặt vé tự chủ hạ tầng (*self-hosted*)** bằng cách kết hợp **Redis Lua Strict FIFO + Active Session Lease + Adaptive/Predictive Admission** trực tiếp với **PostgreSQL ACID Inventory**, đảm bảo đồng thời tính công bằng, an toàn fail-closed và `oversold = 0`.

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

### 3.3. Virtual Waiting Room, Active Session, Điều tiết thích ứng và Dự báo tải (Phases 06–09A)

- **Queue & Capacity (Phase 06, migration `016`):** `RedisWaitingRoomStore` thực thi toàn bộ thao tác `Join`, `GrantNext`, `BindIntent`, `Activate`, `Release`, `Restore` bằng Lua script nguyên tử; `AdmissionTokens` bảo vệ `AdmissionClaim` (`Subject`, `EventSessionId`, `QueueId`, `GrantId`, `Nonce`, `IssuedAtUtc`, `ExpiresAtUtc`) bằng ASP.NET Data Protection (`TixFlow.WaitingRoom.Admission.v1`).
- **Active Session Lifecycle (Phase 07, migration `017`):** Lease được giữ trong `wr:active:{eventSessionId}` từ lúc `Admitted` (2 phút) → `Bound` (60 giây khi vào Hold Gate) → `Active` (đến đúng `holds.expires_at_utc`) và chỉ giải phóng khi Lua đối chiếu khớp `holdId`. `PolicyLeaseReconciler` dựng lại lease từ `holds.admission_queue_id` trong PostgreSQL trước khi cấp grant sau restart. Nguồn: [Phase 07](../phase-7-waiting-room-active-session.md).
- **Adaptive Admission & Chống lạm dụng (Phase 08, migrations `018`–`019`):** `AdaptiveBudgetUpdater` kết hợp tín hiệu Hold 30 giây (p95 bucket, 429/5xx), độ trễ DB probe và `processing_metrics` của Worker/RabbitMQ để phân loại `Healthy`/`Degraded`/`Stopped` (giảm 50% khi `Degraded`, về `0` khi `Stopped`, cần 3 cửa sổ `Healthy` liên tiếp để tăng tối đa 10%/cửa sổ; quyết định quá 15 giây tự dừng). Lịch sử quyết định lưu PostgreSQL 7 ngày và dọn mỗi giờ. Tầng chống lạm dụng áp quota Redis theo subject/IP và hỗ trợ Cloudflare Turnstile tùy chọn (mặc định tắt). Nguồn: [Phase 08](../phase-8-adaptive-admission.md).
- **AI Dự báo tải (Phase 09A):** Cài đặt thu thập tín hiệu 60 giây, log `ShadowForecast`, huấn luyện mô hình ridge regression có kiểm tra SHA-256 (`Train-WaitingRoomForecast.mjs`, `Evaluate-WaitingRoomForecast.mjs`), metric `Advisory` và chế độ `BoundedAuto` (mặc định tắt, giảm tối đa 20%, chỉ cho phép trên allowlist 1–10 suất diễn khi `Healthy`). Nguồn: [Đặc tả AI dự báo tải](../ai-predictive-admission-spec.md).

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