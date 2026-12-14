# Virtual Waiting Room trong TixFlow

- **Cập nhật lần cuối:** 14/12/2026 *(đồng bộ toàn bộ triển khai Phase 06–09A và nền tảng học thuật đối chiếu từ Koopmans, 2024)*.
- **Tài liệu bổ trợ:** [Đặc tả hình thức, Kendall-Tau & Tính đúng đắn](virtual-waiting-room-formal-spec-and-analysis.md) · [Tổng quan nghiên cứu & Tài liệu tham khảo](related-work-and-bibliography.md) · [Kế hoạch hoàn thiện WR](virtual-waiting-room-completion-plan.md).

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