# Phase 08 — Admission thích ứng và chống lạm dụng

Ngày kiểm tra: 01/12/2026. Migration `018_waiting_room_adaptive_admission.sql` thêm `adaptive_enabled` (mặc định `false`) và bảng `waiting_room_admission_decisions`. Quản trị viên bật theo từng suất diễn qua policy API với `adaptiveEnabled: true`; khi chưa bật, budget tĩnh hiện tại vẫn áp dụng.

## Tín hiệu và quyết định

Mỗi API replica ghi kết quả tạo Hold vào Redis theo cửa sổ 30 giây chung: số request, 429, 5xx và histogram độ trễ. p95 là **cận trên của bucket** (250/500/1.000/2.000/4.000/8.000 ms), không phải percentile chính xác từng request. Controller đọc thêm thời gian truy vấn PostgreSQL (bao gồm chờ connection) và mẫu `processing_metrics` mới nhất của Worker: tuổi mẫu, trạng thái broker, tuổi outbox cũ nhất.

| Tín hiệu | Degraded | Stopped |
| --- | ---: | ---: |
| Hold p95, ít nhất 5 mẫu | ≥2.000 ms | ≥4.000 ms |
| 5xx, ít nhất 5 request | ≥5% | ≥20% |
| 429, ít nhất 5 request | ≥10% | — |
| Truy vấn DB của controller | ≥300 ms | ≥1.500 ms |
| Outbox cũ nhất | ≥15 giây | ≥60 giây |
| Worker/broker | — | Mẫu Worker thiếu hoặc >30 giây; broker không sẵn sàng |

Redis Lua lưu một quyết định chung mỗi cửa sổ tối thiểu 5 giây, gồm budget, phân loại, lý do và signals. `Stopped` đưa budget về 0 ngay khi phân loại đổi; `Degraded` giảm còn một nửa (tối thiểu 1 nếu đang cấp lượt). Phục hồi cần ba cửa sổ Healthy liên tiếp, sau đó tăng tối đa 10% rate cấu hình mỗi cửa sổ. Quyết định Redis quá 15 giây hoặc bị mất khiến Lua grant trả `BUDGET` và không cấp lượt mới. Mỗi quyết định được ghi vào PostgreSQL để tra cứu qua `GET /api/v1/management/event-sessions/{sessionId}/waiting-room-policy/decisions?limit=20` theo quyền Organizer/Admin. API không trả subject, IP, token hoặc secret trong signals.

## Chống lạm dụng

Redis giới hạn mặc định 60 join/phút/subject, 1.000 join/phút/IP và 120 status/phút/subject giữa các replica. IP lấy từ kết nối sau middleware proxy tin cậy; header `X-Forwarded-For` do client tự gửi không được tin khi chưa cấu hình proxy. Vượt quota trả 429 và `Retry-After: 60`. Khi bật Turnstile, hơn 80 subject khác nhau từ một IP trong một phút cần challenge ở join. Backend gửi site key công khai qua 403, frontend render widget và gửi token ở `X-Turnstile-Token`. Backend xác minh `success`, `action=waiting_room` và `hostname` khớp `Frontend:Origin` bằng [Siteverify](https://developers.cloudflare.com/turnstile/get-started/server-side-validation/); token bị từ chối hoặc provider lỗi không tạo queue entry. Kết quả xác minh được cache cho subject/IP/sale tối đa 10 phút trong Redis. Hold API vẫn yêu cầu admission token của chính subject, nên gọi trực tiếp API không vượt gate.

Turnstile mặc định tắt. Để bật cần site key ở `WAITING_ROOM_TURNSTILE_SITE_KEY`, secret chỉ trong `.env`/secret manager ở `WAITING_ROOM_TURNSTILE_SECRET`, và `WAITING_ROOM_TURNSTILE_ENABLED=true`. Widget dùng [explicit rendering](https://developers.cloudflare.com/turnstile/get-started/client-side-rendering/widget-configurations/) trong checkout và trợ lý. Không đưa secret vào frontend hoặc Git. Giới hạn join/status Redis vẫn hoạt động khi Turnstile tắt.

## Kiểm tra và giới hạn

Test tích hợp dùng PostgreSQL, Redis và RabbitMQ Testcontainers để inject lỗi broker, 5xx Hold, stale decision, recovery, nhiều replica, multi-account challenge, quota và gọi Hold trực tiếp. Toàn bộ backend qua **157/157 test**; TRX: `tests/TixFlow.Api.Tests/TestResults/phase08-full-final.trx`, SHA-256 `e39d8e142b8134858b27e6729fe185efc599e0c18a5e619b921df8d778987ac7`. Frontend qua `npm run lint` và `npm run build`. Docker Compose dev và production parse hợp lệ (production dùng giá trị kiểm tra cho biến bắt buộc).

Đây là kiểm tra local. Chưa có site key/secret thật để thử widget và Siteverify trên browser, chưa đo tải đích ba replica hay soak 30 phút. Bảng quyết định tăng tối đa khoảng 17.280 dòng/ngày/suất diễn khi liên tục Active; [Phase 09](reports/waiting-room-phase09-20261202.md) đã chốt giữ telemetry 7 ngày và dọn mỗi giờ. Việc bật `adaptiveEnabled` và Turnstile cho production cần cổng rollout ở Phase 09; nếu Worker metrics không đến đều, budget sẽ dừng theo thiết kế.
