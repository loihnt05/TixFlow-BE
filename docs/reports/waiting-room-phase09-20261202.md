# Waiting Room Phase 09 — ba replica, cặp smoke đầu tiên

Kết quả tiếp theo: [chiến dịch ba cặp 5.000 join ngày 03/12/2026](waiting-room-phase09-scale-20261203.md) đạt gate tính đúng nhưng không đạt gate độ trễ. Các cổng bên dưới phản ánh trạng thái tại thời điểm smoke đầu tiên.

Ngày đo: 02/12/2026. Đây là phép kiểm tra local ban đầu, chưa phải campaign 5.000 join/1.000 admission hoặc soak 30 phút. Runner dùng ba API sau Nginx, mỗi API giới hạn 0,666 CPU và 341 MiB; tổng API xấp xỉ 2 CPU/1 GiB. PostgreSQL 1 CPU/512 MiB, Worker 0,5 CPU/512 MiB và Redis 0,5 CPU/256 MiB. Hai run dùng cùng image `sha256:859743bfd51e376419abd6f37f7078c462415d71178543e5f9d06ba5dd0fe6d0`, cùng hash harness/source, dataset, 100 join trong một giây và 50 vé. Active chạy trước Disabled.

| Run | Mode | Join | Admitted | Hold/Paid/Ticket | Conflict | Status p95 | Hold p95/p99 | Join→decision p95 | Paid→Ticket p95 |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `20261202t140558946z` | Active | 100 | 100 | 50/50/50 | 50 | 309,90 ms | 3.837,58 / 4.792,35 ms | 19,72 s | 2,13 s |
| `20261202t140844390z` | Disabled | 100 | 0 | 50/50/50 | 50 | — | 8.720,83 / 8.815,60 ms | 9,62 s | 3,75 s |

Cả hai `result.json` ghi `passed=true`: không có technical error, failed check, dropped iteration, oversell, thiếu vé sau Paid hoặc queue còn lại. Đó là **cổng tính đúng** của smoke runner. Active Hold p95 **3.837,58 ms**, cao hơn ngưỡng local **3.000 ms** đã khóa cho campaign 100 join trước đó; vì vậy **không đạt cổng độ trễ tham chiếu**. Cặp run chỉ là một mẫu; chênh lệch giữa Active/Disabled chưa đủ để kết luận cải thiện ổn định. Profile ba replica có phân bổ CPU khác profile một replica của campaign cũ.

Trong `pg-stat-statements.json`, câu `UPDATE ticket_inventories ... held_quantity +` có 100 lần gọi ở mỗi mode; tổng thời gian Active 73,75 giây, Disabled 429,47 giây. Đây là thời gian SQL cộng dồn trên nhiều request đồng thời, không phải thời gian tường hay phép đo lock wait trực tiếp. Nó xác định dòng inventory chung là điểm cần điều tra trước campaign lớn.

Raw k6 nằm tại `artifacts/waiting-room/20261202t140558946z-active/raw.json.gz` (SHA-256 `4d13114a6b06e7b5c7f4da6ca7318637d00f3b6464abd4cc6fb92b0f55f9870d`) và `artifacts/waiting-room/20261202t140844390z-disabled/raw.json.gz` (SHA-256 `d5bb2f4e9ec85d480eb1a2bdb6b7e4009f7541f654cfbf7a632247595565bc9f`). Các thư mục ignored local còn chứa `manifest.json`, `summary.json`, `invariants.json`, `pg-stat-statements.json`, `services.log` và `result.json`. Không có raw artifact trong Git.

Migration 019 thêm index thời gian cho `waiting_room_admission_decisions`. Controller xóa telemetry quá 7 ngày khi khởi động và tối đa mỗi giờ sau đó; nhiều replica có thể chạy cùng predicate. Test tích hợp `ControllerPrunesOldDecisionsAndKeepsRecentOnes` đạt 1/1 với PostgreSQL, Redis và RabbitMQ cô lập. Chính sách này không xóa audit hoặc dữ liệu booking.

Backend Release build đạt 0 warning, 0 error. Bộ regression `Category!=Baseline` đạt **156/156**, TRX local `tests/TixFlow.Api.Tests/TestResults/phase09-regression.trx` có SHA-256 `11f1b9de17ffce66c59e0bfca61cf6d6266dabce3c1d638d600af90a1754d445`. Docker Compose ba replica `config --quiet` và `git diff --check` đều đạt.

## Cổng còn mở

- Chốt workload và SLO của campaign ba replica trước khi chạy; điều tra Hold p95 vượt ngưỡng tham chiếu.
- Chạy ba cặp Active/Disabled ở quy mô 5.000 join và ít nhất 1.000 admission, thu raw/metric/invariant từng run, kiểm tra capacity và FIFO.
- Chạy soak 30 phút, diễn tập Redis kill/restart, mất mạng và controller failover trên môi trường phù hợp; xác minh fail closed và khôi phục.
- Chỉ quyết định rollout sau khi các cổng trên đạt và có diễn tập rollback trên môi trường triển khai.
