# Phase 07 — Active session của Waiting Room

Ngày kiểm tra: 01/12/2026. Phase này mở rộng giới hạn `maxConcurrentAdmissions` từ grant chưa dùng sang toàn bộ thời gian Hold còn active, gồm cả checkout và payment đang xử lý. Policy mặc định vẫn là `Disabled`.

## Vòng đời slot

| Trạng thái Redis | Thời hạn | Chuyển tiếp |
| --- | --- | --- |
| `Admitted` | 2 phút | Admission token gắn một Hold intent. |
| `Bound` | 60 giây | Giữ slot trong lúc transaction tạo Hold; replay chỉ chấp nhận cùng idempotency key và request hash. Nếu không có Hold commit, lease tự hết hạn. |
| `Active` | Đúng `holds.expires_at_utc` | Hold đã commit, qua checkout vẫn giữ slot; heartbeat chỉ xác nhận trạng thái và dựng lại lease thiếu, không kéo dài deadline. |
| `Completed` hoặc `Expired` | Không tính capacity | Hủy Hold hoặc Hold kết thúc do payment/timeout. Redis Lua so khớp Hold ID trước khi giải phóng, nên release lặp hoặc nhầm Hold không mở thêm slot. |

`wr:active:{eventSessionId}` là Sorted Set chung giữa replica; Lua `GrantNext` dọn điểm hết hạn và so `ZCARD` với capacity trong cùng thao tác. `holds.admission_queue_id` lưu liên kết bền trong PostgreSQL. Mỗi vòng controller dựng lại lease của Hold còn active **trước** khi cấp grant; khoảng 5 giây một lần đối soát và giải phóng lease đã kết thúc trong DB. Khi Redis không sẵn sàng, controller không cấp grant mới. Slot của Hold tự hết hạn theo deadline nếu worker xử lý expiry chậm.

Client có thể gọi `POST /api/v1/waiting-room/active/{holdId}/heartbeat` bằng token của Customer sở hữu Hold. Response `data.expiresAtUtc` là deadline cố định. Người khác nhận 404; Hold hết hạn hoặc đã hoàn tất nhận 409. Không cần heartbeat để duy trì slot: hoạt động nghiệp vụ và controller cùng dựa trên hạn Hold ở PostgreSQL.

## Kết quả kiểm tra local

- `dotnet build src/TixFlow.Api/TixFlow.Api.csproj -c Release`: đạt, 0 warning/error.
- Nhóm `WaitingRoomTests`, `WaitingRoomResilienceTests`, `WaitingRoomActiveSessionTests`: **22/22 pass** trên Testcontainers PostgreSQL, Redis, RabbitMQ. TRX local: `tests/TixFlow.Api.Tests/TestResults/waiting-room-phase07-20261201.trx` (SHA-256 `364777964946B4FECAC3029D2E2744CE90C9F45D67A6DF342AD841F215D1B2B8`).
- Regression backend: **145/145 pass**, 0 fail/skip; TRX local `tests/TixFlow.Api.Tests/TestResults/phase07-regression-20261201.trx` (SHA-256 `2BACA9411CCA15DB4CB02C606D2050A4A0CC1BD11D721476FD47C2F22103F517`).
- Ca mới kiểm tra hai API host cùng giữ capacity qua Bound/Active, release sai Hold và release lặp, heartbeat đúng quyền/deadline, cancellation mở slot kế tiếp, dựng lại slot sau khi xóa trạng thái Redis và khởi động replica, payment success và Hold expiry.

Kết quả trên là test tích hợp local. Browser E2E với tài khoản nghiệm thu, restart Redis có AOF trên môi trường triển khai, tải ba replica và soak dài vẫn thuộc cổng sau. Không suy ra SLO production từ 22 test này.

## Triển khai và theo dõi

Áp dụng migration `017_waiting_room_active_holds.sql` trước khi chạy API mới. Khi bật policy, so `tixflow_waiting_room_active_slots` với `maxConcurrentAdmissions`; metric là tổng trên cùng Redis và được mỗi replica lấy mẫu, nên dùng `max`, không cộng các replica. Nếu số slot không giảm sau payment/cancel, kiểm tra `holds.status`, `admission_queue_id`, lỗi controller và kết nối Redis; tạm chuyển policy sang `Paused` trong lúc điều tra.
