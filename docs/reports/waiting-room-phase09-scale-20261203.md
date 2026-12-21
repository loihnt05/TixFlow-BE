# Waiting Room Phase 09 — chiến dịch 5.000 join

Đo local trên source Phase 09 ngày 02–03/12/2026. Đây là kết quả validation của profile tải cô lập, không phải nghiệm thu production. Lệnh, dữ liệu seed, giới hạn tài nguyên và ngưỡng đã khóa nằm trong [hồ sơ validation](../phase-9-waiting-room-validation.md). Artifact đầy đủ nằm trong thư mục ignored local `artifacts/waiting-room/phase09-campaign-20261202t153708131z/`; `audit.json` kiểm tra lại raw k6 của cả sáu run.

## Chiến dịch ba cặp Active/Disabled

Ba cặp chạy tuần tự, đảo thứ tự ở cặp 2. Cả sáu dùng cùng image ID `sha256:0ce50d47289a2fe89c290facb0a1a0525d92024e4ee0776b07bf0c52d9d6021c`, hash source/harness, dữ liệu, quota và tài nguyên; `sameInputs=true`, `pairsComplete=true`. Image được build từ working tree trước commit (`revision=a8ab86f`, `dirty=true`); manifest lưu SHA-256 của từng input để kiểm tra bản đo. Mỗi run có đúng 5.000 HTTP join `200`, 0 lỗi kỹ thuật, 0 check lỗi, 0 dropped iteration, 50 Hold, 950 conflict do hết 50 vé, 0 oversell/inventory mismatch và queue rỗng. Mỗi Active run có đúng 1.000 admission và 4.000 lượt bỏ hàng đợi có chủ đích. Disabled đi thẳng đến Hold. Join completion span trong raw thay đổi từ 2,5 đến 31,8 giây; 5.000 là số request được đề nghị, không phải bằng chứng rằng tất cả bắt đầu trong cùng một giây.

| Cặp | Run | Mode | Join p95 | Status p95 | Hold p95 / p99 | Join→decision p95 | Gate độ trễ |
| --- | --- | --- | ---: | ---: | ---: | ---: | --- |
| 1 | `20261202t153708310z` | Active | 12,59 s | 93 ms | 2,42 / 6,48 s | 107,72 s | Đạt |
| 1 | `20261202t154103819z` | Disabled | 10,82 s | — | 5,58 / 9,47 s | — | Đạt |
| 2 | `20261202t154250597z` | Disabled | 7,05 s | — | 3,66 / 4,14 s | — | Đạt |
| 2 | `20261202t154529297z` | Active | 13,56 s | **619 ms** | 4,25 / 6,87 s | 105,61 s | **Không đạt** status p95 ≤500 ms |
| 3 | `20261202t154846052z` | Active | **38,61 s** | 25 ms | 1,36 / 2,81 s | 133,15 s | **Không đạt** join p95 ≤30 s |
| 3 | `20261202t155302969z` | Disabled | 13,33 s | — | 5,63 / 9,17 s | — | Đạt |

Gate tính đúng đạt; gate độ trễ **không đạt** do hai Active run. Median ba Active join p95 là 13,56 s, status p95 93 ms, Hold p95 2,42 s và join→decision p95 107,72 s, nhưng median không xóa hai lần vượt ngưỡng. Vì vậy chưa thể kết luận profile 5.000 join đạt yêu cầu Phase 09 hay cho phép rollout. Disabled Hold p95 là 3,66–5,63 s; gate của Disabled chỉ ràng buộc join p95, đúng theo ngưỡng đã khóa trước chiến dịch.

Các pilot và chiến dịch thất bại trước đó vẫn được giữ ở `artifacts/waiting-room/`. Chúng phát hiện giới hạn connection PostgreSQL, bộ nhớ k6, backlog Nginx, timeout Redis và dữ liệu tên người dùng không khớp JWT. Pilot cuối với profile cố định đạt toàn bộ gate nhưng không được tính vào ba cặp độc lập. Thay đổi `AsyncTimeout` Redis từ 1 s lên 3 s giới hạn thời gian chờ trong burst; lỗi Redis vẫn phải fail closed. Các run trên không có lỗi Redis hay HTTP 5xx, nên nguyên nhân hai tail latency miss chưa được xác định từ service log.

Raw k6 của Active cặp 3 cho join `http_req_waiting` p95 khoảng 37,90 s, trong khi `http_req_connecting` p95 khoảng 103 ms. Với status của Active cặp 2, waiting p95 khoảng 620 ms và blocked p95 dưới 1 ms. Đây là bằng chứng thời gian chờ phản hồi chiếm phần lớn tail trong hai run, chưa xác định được service hoặc câu lệnh nào gây ra nó. `pg_stat_statements` của ba Active run ghi 5.000 câu đọc sale status và 5.000 câu đọc policy; thời gian SQL trung bình của các câu này đều dưới 1 ms. Cần đo theo request/span và CPU/RAM liên tục khi điều tra.

Đối chiếu lại `services.log` với raw k6: Active cặp 2 có API join p95 khoảng 12,20 s và client join p95 13,56 s; API status p95 384 ms và client status p95 619 ms. Active cặp 3 có API join p95 khoảng 11,71 s so với client 38,61 s; API abandon p95 khoảng 4,76 s so với client 31,38 s. Đây là các phân vị của hai tập đo độc lập, không được trừ trực tiếp để suy ra thời gian chờ của một request. Chênh lệch lớn ở cặp 3 cho thấy cần đo thêm tại Nginx và ghép request bằng correlation ID trước khi quy nguyên nhân cho API, proxy hoặc k6. Source sau chiến dịch đã bổ sung access log thời gian Nginx không ghi URI/token, log thời gian từng chặng Join khi bật `-Diagnostics`, và thu log Nginx vào artifact. Các số đo mới chỉ áp dụng cho lượt chạy sau, không thay đổi kết quả chiến dịch này.

## Evidence và giới hạn

`audit.json` ghi SHA-256 từng `raw.json.gz`, số HTTP join theo status, p95/p99 và join completion span; `manifest.json`, `compose.yml`, `summary.json`, `invariants.json`, `pg-stat-statements.json`, `services.log` và `result.json` nằm trong từng thư mục run. Kết quả dùng ba API replica, mỗi replica 1 CPU/512 MiB, PostgreSQL 2 CPU/1 GiB, Redis 1 CPU/512 MiB, Nginx 1 CPU, Worker 0,5 CPU, k6 2 CPU/2 GiB. Đây là **giới hạn cấu hình**, chưa phải số CPU/RAM sử dụng đo theo thời gian. Profile chỉ mô phỏng khách đã đăng nhập; first-login synchronization không thuộc phép so sánh.

SHA-256 của raw k6 theo thứ tự bảng: `b0f820edfd5f395c7c81e9ab3e8d7b0ebfecafb95bab48c61e02629f95237a42`, `3d00f670f7fad1affede4a0064039851a7c1e9fe38ea16bdadd7e2990d5b48f6`, `f18c1279fffcf3e97bbc28e5f6686912d8dd8680ecc14180712df36f5cac2a17`, `b4965e42dab567ca44cde084cf7b68c73480a65455099d222254abe07df3cf9f`, `91dc85c7fffce4a6caccd75a599682b176901e3bdb1adf34fd4cd6f9245f58cc`, `0a503f579179d24f168ba5679568b26209bb2dd15c7f84c28f597de2f3efe64d`.

## Soak 30 phút

Run `20261203t130527260z` dùng cùng image với campaign, ba API replica trên profile smoke, 1.000 arrival trải đều 1.800 giây (raw join completion span 1.797,2 giây), 5 grant/s. `Summarize-WaitingRoomPhase09Soak.mjs` đọc raw/summary/manifest/invariant và ghi `soak-audit.json`: **correctnessPassed=true, latencyPassed=true**. Đúng 1.000 join `200`, 1.000 admission, 50 Hold, 50 Paid, 50 Ticket, 950 conflict hết vé; không có technical error, failed check, dropped iteration, rejection, expiry, undecided, inventory mismatch, oversell hoặc queue còn lại. K6 ghi 1.001 iteration do một iteration ở ranh giới 1.800 giây; guard trong script không gửi HTTP cho index ngoài 1.000. Raw SHA-256: `ede884c164d1c698cbda3c51966a5e4b79894cb05a908bdf7ff8fe7e670277c6`.

| Gate soak đã khóa | Kết quả p95 | Ngưỡng |
| --- | ---: | ---: |
| Status | 7,82 ms | ≤500 ms |
| Hold | 23,69 ms | ≤3.000 ms |
| Join→decision (kể cả Hold) | 5,22 s | ≤30 s |
| Paid→Ticket | 1,09 s | ≤15 s |

Sáu ảnh chụp `docker stats` có timestamp nằm trong artifact soak: API mỗi replica dùng khoảng 120–135 MiB, PostgreSQL 146–160 MiB, Redis 8–15 MiB, k6 492–499 MiB ở các thời điểm lấy mẫu. Đây là ảnh chụp rời rạc dưới tải thấp 0,56 arrival/s, không đại diện peak campaign 5.000 join và không thay thế monitoring liên tục.

## Fault checks và cổng còn mở

Backend regression `Category!=Baseline` trên source cuối **156/156 đạt**, 0 skipped, 0 failed. TRX local `tests/TixFlow.Api.Tests/TestResults/phase09-final-regression.trx` có SHA-256 `6a2f02887f97e9576c9b6e57177b5913d686de5e697bffad0f9b5cae978e7b91`. Trong đó `WaitingRoomResilienceTests` kiểm tra hai API host chia sẻ capacity/FIFO, Redis stop → grant thất bại → restart giữ queue/FIFO, thay controller replica vẫn drain theo budget, Hold fail closed khi endpoint Redis không sẵn sàng và không cho bật lại policy Active khi Redis lỗi. Các test endpoint unavailable mô phỏng endpoint không truy cập được; chúng không gây network partition thực tế trong topology triển khai.

Chưa có diễn tập đứt mạng thực tế, PostgreSQL suy giảm hoặc rollback trên môi trường triển khai. Hai tail latency miss của campaign vẫn là cổng chính chặn đóng Phase 09 và rollout.
