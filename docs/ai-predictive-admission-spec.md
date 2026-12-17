# Đặc tả đề xuất — AI dự báo tải và Điều tiết Lưu lượng cho Virtual Waiting Room

Ngày đề xuất: 06/12/2026 · **Cập nhật định hướng DVWR (QPID + SWIM + TAG): 17/12/2026.** Thành phần này bổ sung cho admission thích ứng theo tín hiệu hiện tại ở [Phase 08](phase-8-adaptive-admission.md) và là mảnh ghép trọng tâm của **`DVWR-P7` / `DVWR-P9`** (kết hợp đối chứng Rust tại `DVWR-P8`) trong [lộ trình Distributed Virtual Waiting Room](distributed-waiting-room-roadmap.md); không dùng AI Booking Assistant để ra quyết định hạ tầng.

## Ý nghĩa của chức năng Điều tiết Lưu lượng được Kiểm soát bằng AI (Cao tải / Thấp tải)

Trong cả kiến trúc phòng chờ tập trung lẫn phòng chờ phân tán kiểu Koopmans (2024), việc giữ tham số xả cố định hoặc chỉ điều chỉnh *bị động* (đợi DB/API nghẽn mới bóp lượt) đều tồn tại hai điểm yếu đối lập:
1. **Khi lưu lượng tăng đột biến (*High Traffic / Flash Surge*):** Phản ứng muộn khiến cơn sóng request đầu tiên kịp tràn qua cổng làm cạn connection pool và tăng tranh chấp khóa PostgreSQL. Điều tiết bằng AI cho phép **nhận diện sớm xu hướng tăng tải (1–5 phút tới)** để:
   - **Tắt ngay Fast-path User Slots (`fastPathSlots = 0`)** nhằm kích hoạt hàng chờ QPID chủ động *trước khi* bão truy cập chạm Booking API;
   - **Co hẹp có biên tốc độ xả / `desired_user_count` của TAG Root** để làm phẳng đỉnh tải (*peak shaving*) và giữ ổn định Hold p95/p99;
   - **Kéo giãn nhẹ nhịp `next_refresh_time`** (có jitter) nhằm ngăn bão polling (*polling storm*) lên các node DVWR.
2. **Khi lưu lượng thấp hoặc đang rút sau cao điểm (*Low Traffic / Post-Surge Recovery*):** Giữ cơ chế xếp hàng cứng hoặc mức xả quá thận trọng tạo ra **ma sát trải nghiệm không cần thiết** (*unnecessary user friction*, hạn chế được nêu tại Koopmans Mục 9.2) và làm tăng tỷ lệ khách bỏ cuộc. Điều tiết bằng AI khi xác nhận tải dự báo ở mức thấp ổn định **đồng thời** tín hiệu sức khỏe hệ thống thực tế `Healthy` liên tiếp qua ngưỡng *hysteresis* sẽ:
   - **Mở rộng dần `desired_user_count` / tốc độ xả** (tăng từng bước có kiểm soát) để xả cạn hàng chờ nhanh hơn sau cao điểm;
   - **Cấp phát Fast-path User Slots (`fastPathSlots > 0`)** về các node DVWR khi hàng chờ rỗng để khách mới nhận ngay `Pass` đi thẳng vào mua vé mà không phải chờ qua trang phòng chờ;
   - **Gợi ý tối ưu tài nguyên cụm** (thu gọn an toàn các node DVWR dư thừa qua Dynamic Spanning Tree Membership khi hết đợt mở bán).

> **Nguyên tắc an toàn cốt lõi (*Deterministically Bounded AI*):** AI đóng vai trò **tín hiệu điều khiển chủ động có biên khóa cứng**, luôn nhường quyền phủ quyết cho tín hiệu sức khỏe tức thời (`Stopped`/`Degraded`), không phá vỡ công bằng FIFO ($\tau \le 0{,}005$), không tự nâng vượt trần `maxConcurrentAdmissions` và không ảnh hưởng bất biến `oversold = 0` trên PostgreSQL.

## Mục tiêu và phạm vi

- Dự báo số lượt **join mới/giây** và số request **status, Hold/giây** theo từng suất diễn trong 1, 5 và 15 phút tới; kèm khoảng bất định và thời điểm dự báo. Phân biệt người dùng duy nhất, request polling và lượt được cấp quyền, tránh gọi tất cả là “lưu lượng khách”.
- Cảnh báo trước khi tải dự kiến chạm ngưỡng an toàn của API, Redis, PostgreSQL hoặc Worker, để người vận hành biết suất diễn nào, khoảng thời gian nào và tín hiệu nào dẫn đến cảnh báo.
- Đề xuất `targetGrantsPerSecond` cho từng suất diễn và nhịp polling phù hợp trong biên cấu hình; giảm cấp lượt sớm khi dự báo tăng đột biến, tăng dần khi sức khỏe hệ thống xác nhận còn dư địa. Không thay đổi `maxConcurrentAdmissions`, TTL Hold hay tồn kho vé bằng dự báo.
- Giữ bất biến `activeUsers ≤ capacity`, FIFO theo chính sách, không oversell, Hold gate fail-closed và quyền can thiệp của Admin/Organizer.

## Dữ liệu và luồng quyết định

1. Thu thập theo cửa sổ 10–30 giây: join/status/Hold theo suất diễn, người dùng duy nhất, queue depth và tốc độ tăng, grant/consume/abandon, lỗi 429/5xx, Hold p95/p99, DB probe/pool, Redis và Worker/broker. Dùng lịch mở bán/sức chứa/cấu hình chiến dịch làm đặc trưng biết trước; chỉ dùng dữ liệu quá khứ tại thời điểm dự báo. Không đưa JWT, IP thô, prompt, QR hoặc thông tin cá nhân vào tập huấn luyện.
2. Job dự báo chạy ngoài đường request và lưu `forecast`, `confidence`, `modelVersion`, `inputWindow`, `generatedAtUtc`, `expiresAtUtc` cùng chất lượng dữ liệu. Cần đủ mẫu tối thiểu và metric còn mới; dự báo quá hạn, thiếu dữ liệu hoặc model lỗi được đánh dấu `Unavailable`.
3. Bộ điều khiển tính **đề xuất có giới hạn**: `candidateRate = clamp(AI target, configuredMinRate, configuredMaxRate)` và `effectiveRate = min(candidateRate, deterministicSafeRate)` (đơn vị grant/giây). Redis vẫn kiểm tra riêng số slot active so với `maxConcurrentAdmissions` khi cấp từng grant. Quyết định còn chịu quy tắc `Stopped`, hysteresis, tăng dần, stale decision và Redis fail-closed hiện có. AI không ghi trực tiếp grant vào Redis hoặc mở Hold gate. Nếu AI không khả dụng, quay về admission thích ứng hiện tại; nếu tín hiệu an toàn hiện tại mất hoặc suy giảm nghiêm trọng, áp dụng quy tắc dừng hiện tại.
4. Chỉ phát cảnh báo và ghi dự báo trong giai đoạn `Shadow`. Sau đối chứng đạt, chuyển `Advisory` để operator duyệt; sau đó mới thử `BoundedAuto` trên một số suất diễn. Mọi chế độ có kill switch và rollback ngay về bộ điều khiển hiện tại; `Disabled` là mặc định production.

## Hợp đồng đầu ra và vận hành

| Trường | Ý nghĩa |
| --- | --- |
| `saleId`, `windowStartUtc`, `horizonSeconds` | Suất diễn và khoảng dự báo; không gộp tải giữa các suất diễn |
| `predictedJoinsPerSecond`, `predictedStatusRps`, `predictedHoldRps` | Dự báo ba loại tải riêng biệt |
| `lowerBound`, `upperBound`, `confidence`, `dataQuality` | Độ bất định và khả năng dùng dự báo; không tự động hóa khi chất lượng thấp |
| `riskLevel`, `trafficRegime`, `reasonCodes`, `recommendedGrantsPerSecond`, `recommendedDesiredUsers`, `recommendedFastPathSlots`, `recommendedPollAfterMs` | Phân loại chế độ lưu lượng (`Low` / `Normal` / `HighSurge`), cảnh báo và bộ đề xuất điều tiết giải thích được bằng metric cho cả nhánh `RedisFifo` lẫn cụm DVWR (`TAG desired_user_count`, `fastPathSlots`, `next_refresh_time`) |
| `modelVersion`, `generatedAtUtc`, `expiresAtUtc` | Truy vết, kiểm tra độ mới và rollback |

Thông báo cho operator khi dự báo vượt ngưỡng đã cấu hình trong hai cửa sổ liên tiếp hoặc khi tín hiệu hiện tại đã vào `Degraded`/`Stopped`; gửi qua kênh alert vận hành đang dùng, chống lặp và ghi cả lúc phục hồi. Dashboard hiển thị thực đo so với dự báo, budget AI đề xuất so với budget thực được áp dụng, lý do giới hạn và số lần fallback. API quản trị chỉ cho phép vai trò có quyền đọc theo suất diễn; thay đổi chế độ cần version, lý do và audit như policy hiện tại.

## Lộ trình và tiêu chí nghiệm thu

1. **Dataset và baseline:** lưu telemetry theo cửa sổ với thời gian UTC, version schema và quy tắc khử trùng lặp; tạo các kịch bản mở bán bình thường, flash crowd, bot/polling bất thường, Redis/DB/Worker suy giảm. Chốt trước các ngưỡng SLO và chi phí vận hành. So sánh với baseline dự báo đơn giản và admission thích ứng hiện tại.
2. **Dự báo ngoại tuyến:** huấn luyện/đánh giá theo thứ tự thời gian, tách sự kiện và ngày giữa train/test để tránh leakage. Báo MAE hoặc WAPE cho từng horizon, recall/precision cảnh báo cao tải, lead time, sai số khoảng bất định và kết quả khi gặp sự kiện chưa từng thấy; không chỉ báo một điểm số tổng.
3. **Shadow trên tải thật hoặc replay:** không điều khiển grant; đo độ trễ suy luận, metric stale, số cảnh báo giả/bỏ sót, mức dự báo lệch và chi phí. Chỉ chuyển bước khi ngưỡng pass/fail được khóa trước và có raw evidence cho toàn bộ run, kể cả run thất bại.
4. **Advisory rồi BoundedAuto:** đối chứng cùng workload/seed/hạ tầng với controller hiện tại ở 3 API replica, 5.000 join/1.000 admission và soak 30 phút. Đo Hold/status/join p95/p99, queue wait, throughput, 429/5xx, alert lead time, budget dao động, fairness, `activeUsers ≤ capacity` và `oversold=0`. Inject model timeout/sai dự báo, metric stale, Redis/network/DB/Worker lỗi và xác nhận fallback/rollback không bypass gate.
5. **Cổng triển khai:** giải quyết các gate độ trễ Phase 09 đang fail trước khi quy công cải thiện cho AI. Production chỉ bật theo từng suất diễn, có operator theo dõi, canary và rollback; không suy kết quả local thành SLA production.

Không chọn model hoặc ngưỡng chất lượng cố định trước khi có dataset baseline. Ưu tiên mô hình chuỗi thời gian nhỏ, có thể tái lập và chạy cục bộ; lựa chọn model cuối cùng phải dựa trên kết quả dự báo, độ trễ và chi phí đo được.

## Tiến độ hiện thực ban đầu

Đã thêm bộ đếm tổng hợp join/status/Hold theo suất diễn trong Redis, cửa sổ 60 giây, bộ dự báo xu hướng baseline cho 1/5/15 phút, metric Prometheus và cảnh báo high-traffic ở chế độ `ShadowEnabled`. Mặc định chế độ này tắt; bật bằng `WaitingRoom:Predictive:ShadowEnabled=true` trên môi trường thử nghiệm. Ngưỡng `AlertJoinsPerSecond` và `MinimumObservedJoins` cần chốt theo workload trước khi dùng cảnh báo để vận hành. Bộ đếm join là **số request join**, gồm cả reconnect, chưa phải số người duy nhất. Metric forecast hiện tổng hợp across active sales; log cảnh báo có `sessionId`.

Khi Shadow bật, log `ShadowForecast` ghi tối đa một mẫu/30 giây/suất diễn/API replica với hai cửa sổ số đếm và dự báo một phút, không ghi subject/IP/token. Sau khi xuất log Serilog JSONL của **một** model version, chạy `node scripts/Evaluate-WaitingRoomForecast.mjs <log.jsonl> <alert-joins-per-second>` để tính MAE/WAPE và precision/recall cảnh báo cho horizon một phút từ cửa sổ quan sát sau đó. Output có `pairedOneMinute`; nếu bằng 0 thì không kết luận chất lượng. Công cụ khử mẫu trùng theo suất diễn/cửa sổ 30 giây giữa các replica. Công cụ chưa chấm horizon 5/15 phút hoặc lead time cảnh báo.

Đây là **baseline thống kê để lấy dữ liệu và đối chứng**, chưa phải model AI đã huấn luyện, chưa có đánh giá sai số dự báo, confidence, lịch sử forecast bền vững hoặc điều khiển grant tự động. Không bật `BoundedAuto` từ phần hiện thực này.

### Huấn luyện model có giám sát

Khi đã thu đủ log Shadow từ nhiều suất diễn và đã tách train/test theo `sessionId`, chạy:

```bash
node scripts/Train-WaitingRoomForecast.mjs train.jsonl test.jsonl model.json
```

Script khử mẫu trùng giữa replica theo cửa sổ 30 giây, yêu cầu ít nhất ba suất diễn train, hai suất diễn test, 20 cửa sổ train và 5 cửa sổ test cho mỗi horizon. Nó tính MAE/WAPE trên tập test và MAE baseline cùng tập, ghi provenance trong artifact và chặn xuất model nếu bất kỳ loại tải/horizon nào kém baseline. Không dùng cùng suất diễn cho train và test. Model là ridge regression với bốn đặc trưng cho từng loại tải/horizon; chưa phải bằng chứng có khả năng dự báo tốt ngoài workload kiểm tra. Chỉ dùng model khi kết quả test được review. Script in SHA-256 của file model; đặt file đã review trên máy chạy API, cấu hình `WaitingRoom:Predictive:ModelPath`, `WaitingRoom:Predictive:ModelSha256` và `ShadowEnabled=true`, rồi khởi động lại API. Khi `ModelPath` trống, API dùng baseline. Không commit log vận hành hoặc model chưa review vào Git.

Khi `BoundedAutoEnabled=false` (mặc định), model chỉ thay đổi dự báo và cảnh báo Shadow. Mã đã có đường điều khiển thử nghiệm `BoundedAutoEnabled=true`: yêu cầu Shadow, model ridge có SHA-256 đã pin, allowlist 1–10 suất diễn, policy `adaptiveEnabled=true`, sức khỏe `Healthy` và ít nhất 20 Hold request trong 60 giây; cap dự báo chỉ được giảm tối đa 20% so với `maxGrantsPerSecond`. Redis vẫn áp dụng budget thích ứng, capacity và trạng thái `Stopped`. Lỗi dự báo quay về budget thích ứng hiện tại. Quyết định lưu cap, model version và Hold RPS dự báo trong signals. **Chưa bật trên production:** cần đánh giá khoảng bất định, cảnh báo, drift và đối chứng canary trước khi cho phép `BoundedAuto` trên suất diễn thật.

Shadow cũng ghi `RecommendedGrantsPerSecond` và `RecommendationReason`: khi Hold RPS dự báo chạm 80% rate cấu hình, heuristic đề xuất tối đa 80% rate đó; các trường hợp khác giữ rate cấu hình. Đây là **giả thuyết để đo đối chứng**, chưa được dùng để cấp lượt và chưa chứng minh cải thiện SLO hoặc thời gian chờ. Metric tổng `tixflow_waiting_room_forecast_recommended_grants_per_second` phải được so với budget thực tế, không được diễn giải như rate đang áp dụng.
