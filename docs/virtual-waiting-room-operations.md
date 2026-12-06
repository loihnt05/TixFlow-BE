# Vận hành Virtual Waiting Room

## Trước khi mở một đợt bán

Áp dụng migration `014_waiting_room_policies.sql`, `015_waiting_room_policy_version.sql`, `016_waiting_room_admission_capacity.sql`, `017_waiting_room_active_holds.sql`, `018_waiting_room_adaptive_admission.sql` và `019_waiting_room_decision_retention.sql`. Kiểm tra API `/health/ready`, PostgreSQL, Redis có persistence AOF, frontend checkout nhận được `join/status`, và scraper nội bộ đọc `/internal/metrics` khi `Monitoring:Enabled=true`. Policy mặc định là `Disabled`, nên việc deploy code không tự bật hàng chờ.

Admin hoặc Organizer sở hữu sự kiện đọc:

```http
GET /api/v1/management/event-sessions/{sessionId}/waiting-room-policy
Authorization: Bearer <token>
```

Response có `state`, `maxGrantsPerSecond`, `maxConcurrentAdmissions`, `adaptiveEnabled`, `version` và `queueDepth`. `queueDepth: null` nghĩa là không đọc được Redis; **không** xem như hàng chờ rỗng. Việc cấp lượt chỉ chạy khi policy `Active`, sự kiện `Published` và session `OnSale`.

Để bật, gửi đúng `version` vừa đọc và lý do vận hành (10–500 ký tự):

```http
PUT /api/v1/management/event-sessions/{sessionId}/waiting-room-policy
Authorization: Bearer <token>
Content-Type: application/json

{"state":"Active","maxGrantsPerSecond":5,"maxConcurrentAdmissions":500,"expectedVersion":0,"reason":"Open controlled sale for launch"}
```

Server trả `409 POLICY_VERSION_CONFLICT` khi có người khác sửa trước; đọc lại policy rồi quyết định. Bật `Active` trả `503` nếu Redis không sẵn sàng, hoặc `409 SALES_WINDOW_CLOSED` nếu đợt bán chưa mở. Mỗi lần thay đổi ghi `audit_logs` trong cùng transaction với policy, gồm actor, trạng thái/rate trước và sau, version, lý do, queue depth quan sát được và IP.

## Chuyển trạng thái

| State mới | Ảnh hưởng |
| --- | --- |
| `Active` | Controller cấp lượt theo budget Redis chung giữa các replica. Capacity đếm grant chưa dùng, intent đang tạo Hold và Hold còn active qua checkout/payment. Hold mới cần admission token. |
| `Paused` | Không cấp lượt mới; khách đã được cấp lượt vẫn có thể tạo Hold bằng token còn hạn. Dùng khi cần dừng cấp lượt tạm thời. |
| `Closed` | Chặn join và Hold mới; replay Hold đã commit vẫn hoạt động. Status của entry cũ chuyển `Rejected` khi client poll (cache trạng thái tối đa 100 ms). |
| `Disabled` | Mở đường mua trực tiếp, không yêu cầu admission token. Entry cũ chuyển `Rejected` khi poll. Chỉ dùng khi đã chủ động quyết định bỏ Gate; lý do được audit. |

Khi xử lý sự cố, ưu tiên `Paused` hoặc `Closed`; cả hai có thể được ghi ngay cả lúc Redis không kết nối được. Sau khi Redis hồi phục, kiểm tra `queueDepth`, lỗi controller và kết quả Hold trước khi chuyển lại `Active`. Không dùng `Disabled` như cách tự động chữa lỗi Redis vì nó bỏ Gate.

## Quan sát và cảnh báo

Prometheus scrape API nội bộ mỗi 15 giây. Các metric không gắn nhãn session để tránh tăng cardinality:

- `tixflow_waiting_room_queue_depth`: tổng số entry trong queue Redis của policy chưa Disabled, lấy mẫu khoảng 5 giây/lần trên mỗi API replica. Có thể gồm entry hết hạn chưa được dọn.
- `tixflow_waiting_room_active_policies`: số policy Active của session đang mở bán trên replica.
- `tixflow_waiting_room_active_slots`: tổng slot Redis đang chiếm bởi grant, intent hoặc Hold active, lấy mẫu khoảng 5 giây/lần trên mỗi replica.
- `tixflow_waiting_room_controller_last_success_seconds`: thời điểm vòng controller gần nhất hoàn thành.
- `tixflow_waiting_room_controller_failures_total`: số vòng controller lỗi; log chỉ ghi loại exception.

`deploy/monitoring/alerts.yml` cảnh báo khi queue >100 entry trong 5 phút, controller Active không hoàn thành vòng trong 30 giây, hoặc controller có lỗi. Quan sát thêm tỷ lệ 5xx HTTP, độ trễ status/Hold, Paid→Ticket, RabbitMQ backlog và bất biến inventory. Với nhiều replica, dùng `max` cho queue depth vì mỗi replica quan sát cùng Redis; không cộng các gauge này.

Controller giữ decision telemetry 7 ngày và dọn dữ liệu cũ khi khởi động, sau đó tối đa một lần mỗi giờ trên từng replica. Index thời gian từ migration 019 hỗ trợ truy vấn xóa. Audit log và bản ghi booking không thuộc thao tác dọn này.

## Admission thích ứng và challenge

Khi đã có Worker metrics đều đặn, bật `adaptiveEnabled: true` trên từng policy Active qua `PUT` với `expectedVersion` mới nhất. Đọc `GET /api/v1/management/event-sessions/{sessionId}/waiting-room-policy/decisions?limit=20` để kiểm tra budget, phân loại, lý do và tín hiệu gần đây. Metric `tixflow_waiting_room_effective_grants_per_second` cho biết budget thực tế; `tixflow_waiting_room_adaptive_stopped_policies` và alert `WaitingRoomAdaptiveAdmissionStopped` báo policy bị dừng cấp lượt. Nếu decision cũ quá 15 giây, Redis grant dừng; kiểm tra Worker metrics, broker, outbox, DB và lỗi controller trước khi khôi phục. Các ngưỡng và tốc độ phục hồi ghi trong [Phase 08](phase-8-adaptive-admission.md).

Giới hạn join/status ở Redis mặc định hoạt động không cần Turnstile. Nếu cần challenge, cấu hình `WAITING_ROOM_TURNSTILE_ENABLED=true`, `WAITING_ROOM_TURNSTILE_SITE_KEY` và `WAITING_ROOM_TURNSTILE_SECRET` trong secret manager, đồng thời đặt `Frontend:Origin` đúng hostname checkout. Thử join bằng browser trên staging và xác nhận challenge hợp lệ trước khi bật production. Không log hoặc lưu token challenge; provider không sẵn sàng thì join cần challenge trả 503. Theo dõi số lượng 429/403 và hạ ngưỡng hoặc tắt challenge nếu khách hợp lệ bị ảnh hưởng.

## Điều kiện bật cho khách thật

### Thử dự báo lưu lượng ở chế độ Shadow

Trên staging, đặt `WaitingRoom:Predictive:ShadowEnabled=true` (biến môi trường `WaitingRoom__Predictive__ShadowEnabled=true`) và khởi động lại API. `AlertJoinsPerSecond` mặc định 100 và `MinimumObservedJoins` mặc định 10 là giá trị thử, cần hiệu chỉnh và khóa theo workload trước campaign. Redis giữ các bộ đếm tổng hợp 90 giây; không chứa danh tính khách. Theo dõi `tixflow_waiting_room_forecast_joins_per_second`, `tixflow_waiting_room_forecast_alert_policies`, `tixflow_waiting_room_forecast_failures_total` và `tixflow_waiting_room_forecast_recommended_grants_per_second`. Alert Prometheus `WaitingRoomForecastHighTraffic` và `WaitingRoomForecastUnavailable` chỉ báo quan sát; rate được đề xuất chưa đổi budget hay policy. Log cảnh báo chứa session ID khi vượt ngưỡng hai lần tính liên tiếp.

Nếu dự báo lỗi hoặc tăng độ trễ join/status/Hold, đặt `ShadowEnabled=false` và khởi động lại API. Admission thích ứng hiện tại tiếp tục quyết định cấp lượt. Bản này là baseline thống kê, chưa có model AI được huấn luyện; xem [spec và các cổng nghiệm thu](ai-predictive-admission-spec.md).

`tixflow_waiting_room_forecast_evaluations_total` đếm mẫu dự báo đã so với một phút tiếp theo; `tixflow_waiting_room_forecast_join_absolute_error_per_second` là sai số lớn nhất trong vòng controller gần nhất, có thể về 0 giữa hai lần đánh giá. Dùng log `ShadowForecastError` hoặc bộ đánh giá offline để tổng hợp MAE theo thời gian; không lấy một giá trị gauge tức thời làm chất lượng model.

Khi có model đã huấn luyện và qua đánh giá riêng, mount file JSON chỉ đọc vào **mọi** API replica và đặt `WaitingRoom__Predictive__ModelPath` cùng một đường dẫn, `WaitingRoom__Predictive__ModelSha256` cùng checksum do script huấn luyện in ra. API kiểm tra hash, version, ba horizon và hệ số trước khi controller khởi động; file thiếu/sai khiến dịch vụ không khởi động. Ghi hash model và image digest trong biên bản canary. Gỡ `ModelPath` và `ModelSha256` để quay lại baseline Shadow; tắt `ShadowEnabled` để ngừng lấy mẫu. Mặc định `BoundedAutoEnabled=false` nên model không đổi grant rate.

`WaitingRoom__Predictive__BoundedAutoEnabled=true` chỉ dành cho canary sau khi có kết quả đối chứng và operator theo dõi. Cấu hình 1–10 suất diễn qua `WaitingRoom__Predictive__CanarySessionIds__0=<session-guid>` (thêm `__1`, `__2` nếu cần); không có allowlist thì API từ chối khởi động chế độ này. Bật `adaptiveEnabled` trên đúng policy suất diễn và đặt cùng model/hash/cấu hình trên mọi replica. Đọc decision audit để xác nhận `PREDICTIVE_CAP`, model version và cap; so với Hold latency, queue wait, 429/5xx và `tixflow_waiting_room_effective_grants_per_second`. Đặt `BoundedAutoEnabled=false` rồi restart API để quay về adaptive budget cũ. Không dùng `Disabled` để rollback vì trạng thái đó bỏ Hold gate.

Chỉ chuyển policy production sang `Active` sau khi tập validation độc lập trên tài nguyên tương đương production đạt mọi ngưỡng tính đúng và độ trễ. Benchmark local không thay thế thử nghiệm soak dài, lỗi mạng, failover Redis và diễn tập rollback trong môi trường triển khai thực tế.
