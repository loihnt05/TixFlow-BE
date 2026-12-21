# API phục vụ demo và bàn giao

Cập nhật: **20/12/2026**. Nguồn đầy đủ mới nhất: [OpenAPI](openapi.json) (**62 endpoints**, xuất trực tiếp từ bản `TixFlow.Api` DVWR-P10) và [provenance](openapi-provenance.json). Swagger chỉ mở trong Development; production Nginx chặn Swagger. `docs/api/phase-1.openapi.json` là đặc tả lịch sử, không dùng để suy ra route runtime mới nhất.

Base path `/api/v1`. Dùng bearer JWT của Keycloak đúng audience/role; callback mock dùng service JWT riêng. Không đặt JWT trong URL hoặc commit token. Route có ràng buộc ownership vẫn kiểm tra đối tượng ngay cả khi UI hiển thị nút.

## 1. Luồng đặt vé lõi, Check-in và AI Assistant

| Bước | Method / route | Lưu ý |
|---|---|---|
| Hồ sơ | `GET /users/me` | JWT, đồng bộ người dùng theo `sub` |
| Tìm kiếm | `GET /events` | Catalog public chỉ công bố event hợp lệ |
| Giữ vé | `POST /holds` | Customer; `Idempotency-Key`; kèm `X-Admission-Token` khi suất diễn bật Waiting Room; items all-or-nothing |
| Đọc hold | `GET /holds/{holdId}` | Theo chủ sở hữu/quyền hỗ trợ |
| Hủy | `POST /holds/{holdId}/cancellations` | Theo contract/version của hold; hoàn tồn và giải phóng slot WR đúng một lần |
| Checkout | `POST /holds/{holdId}/checkout` | Chỉ hold còn hiệu lực; retry không tạo order mới |
| Tạo payment | `POST /orders/{orderId}/payments/mock` | Provider giả lập, không thu tiền thật |
| Callback | `POST /payment-webhooks/mock` | Service JWT; không dùng token Customer |
| Đọc đơn | `GET /orders/{orderId}` | Theo chủ sở hữu/quyền hỗ trợ |
| Vé | `GET /tickets?orderId={id}` | Worker phát hành bất đồng bộ |
| QR | `GET /tickets/{ticketId}/qr` | Chủ vé; Admin hỗ trợ cần lý do được audit |
| Check-in | `POST /tickets/check-ins` | Organizer sở hữu event/Admin; idempotency key |
| Assistant | `POST /assistant/messages` | Customer; trả fallback khi provider không khả dụng |
| Xem đề xuất | `POST /assistant/prepare-hold` | Không giữ tồn |
| Xác nhận AI | `POST /assistant/confirm-hold` | `confirmationToken`, `confirmed: true`; Booking kiểm tra lại (gồm WR Gate) |

## 2. Virtual Waiting Room Dual-Engine (`DistributedQpid` & `RedisFifo`) & AI Control

| Bước | Method / route | Quyền / Lưu ý |
|---|---|---|
| Tham gia phòng chờ | `POST /waiting-room/join` | Customer; gửi `eventSessionId` (+ `X-Turnstile-Token` nếu bật challenge); trả `ticket` ký HMAC-SHA256, `nodeId`, `positionEstimate`, `estimatedWaitSeconds`, hoặc cấp ngay `admissionToken` khi `fastPathGranted=true` lúc tải thấp |
| Kiểm tra trạng thái & Failover | `GET /waiting-room/status` | Customer; query `queueId` (+ header `X-Waiting-Room-Ticket` cho `DistributedQpid`); định tuyến dính theo `ticket.node_id`, tự re-queue giữ nguyên `joinTimeMs` nếu nút cũ sập (`requeuedOnFailover=true`), trả `admissionToken` khi `Admitted` |
| Đổi Ticket đã xả sang Pass | `POST /waiting-room/leave` | Customer; đổi signed `Ticket` ở trạng thái `Evicted` lấy signed `Pass` (`admissionToken`) trong chế độ `DistributedQpid` |
| Rời hàng chờ | `DELETE /waiting-room/{queueId}` | Customer sở hữu entry; đánh dấu `Abandoned` và giải phóng slot nếu đã cấp |
| Heartbeat phiên active | `POST /waiting-room/active/{holdId}/heartbeat` | Customer sở hữu Hold; xác nhận deadline cố định `expiresAtUtc`, không gia hạn Hold |
| Đọc chính sách WR | `GET /management/event-sessions/{sessionId}/waiting-room-policy` | Organizer sở hữu event / Admin |
| Cập nhật chính sách WR | `PUT /management/event-sessions/{sessionId}/waiting-room-policy` | Organizer / Admin; `state`, `maxGrantsPerSecond`, `maxConcurrentAdmissions`, `adaptiveEnabled`, `expectedVersion`, `reason`, đồng bộ sang cụm DVWR |
| Lịch sử quyết định thích ứng | `GET /management/event-sessions/{sessionId}/waiting-room-policy/decisions` | Organizer / Admin; query `limit` (dữ liệu lưu 7 ngày, không chứa PII/token) |
| Giám sát điều tiết lưu lượng AI | `GET /management/event-sessions/{sessionId}/waiting-room-policy/ai-control` | Organizer / Admin; trả chế độ lưu lượng (`Low` / `Normal` / `HighSurge`), `effectiveMode`, `effectiveDesiredUsers`, `effectiveFastPathSlots`, `fallbackToDeterministic` và `reasonCodes` |
| Metrics nội cụm DVWR | `GET http://dvwr-node-*:8080/internal/metrics` | Mạng nội bộ `data` cho Prometheus scrape 19 chuỗi metric QPID / SWIM / TAG / AI (không public ra Internet) |
## 3. Quản trị mở rộng và Development Login

| Bước | Method / route | Quyền / Lưu ý |
|---|---|---|
| Quản trị người dùng / đơn / tham dự / thống kê | `GET /management/users`, `/management/orders`, `/management/attendees`, `/management/analytics` | Admin / Organizer theo phạm vi sở hữu sự kiện |
| Dev Login (chỉ Development) | `POST /auth/login` | Chỉ bật ở môi trường `Development` cho Swagger/testing cục bộ; xem [development-login.md](../development-login.md) |

## 4. Quy ước Retry và Xuất lại OpenAPI

Schema body, header bắt buộc, responses và route quản trị chi tiết lấy từ OpenAPI. Với retry, giữ nguyên `Idempotency-Key` và payload; không đổi key chỉ vì client timeout. Với thao tác mới, dùng key mới. `409` có thể là xung đột nghiệp vụ; đọc `code` (hết vé, ghế không còn, quote thay đổi…), không coi mọi `409` là lỗi server. `429` và `503 WAITING_ROOM_UNAVAILABLE` phải tôn trọng `Retry-After`. Không dùng quote UI/cache để quyết định số vé còn.

Để xuất lại OpenAPI sau khi chốt source:

```powershell
dotnet build src/TixFlow.Api -c Release --no-restore
python scripts/Export-Phase13OpenApi.py
```

Script chỉ khởi động assembly trên loopback tạm, tắt provider AI, trỏ DB/Redis vào cổng không có dịch vụ và đọc Swagger. Không gửi request nghiệp vụ; tiến trình được dừng khi xong. OpenAPI không thay thế kiểm thử tính đúng hoặc quyền truy cập.