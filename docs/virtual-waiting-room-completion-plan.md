# Kế hoạch hoàn thiện Virtual Waiting Room (Cập nhật định hướng Distributed QPID + SWIM + TAG)

> **Cập nhật chuyển hướng kiến trúc ngày 17/12/2026:** Dự án chuyển trọng tâm phát triển phân hệ Waiting Room sang mô hình **Distributed Virtual Waiting Room (DVWR) không điểm lỗi đơn (No-SPOF)** dựa trên luận văn *Distributed Virtual Waiting Room* (Koopmans, 2024: **QPID + SWIM + TAG + Dynamic Spanning Tree Membership**). Lộ trình chia pha chi tiết gồm **10 giai đoạn (`DVWR-P1` → `DVWR-P10`)** — bao gồm pha benchmark & kiểm chứng số liệu tốc độ cao bằng **Rust** (`zegevlier/waitingroom`) tại `DVWR-P8` — nằm tại [distributed-waiting-room-roadmap.md](distributed-waiting-room-roadmap.md).
>
> Các giai đoạn **WR Phase 10–14 (nhánh Redis Lua FIFO)** bên dưới được **giữ nguyên làm nhánh đối chứng cơ sở (`WaitingRoom:Engine = RedisFifo`)** để so sánh 4 biến thể (`Disabled` vs `RedisFifo` vs `DistributedQpid` tĩnh vs `DistributedQpid + AI Control`) trong chiến dịch đo tải ở `DVWR-P9`.

Ngày đối chiếu nhánh nền tảng Redis: 27/11/2026 (cập nhật định hướng DVWR: 17/12/2026). Nguồn yêu cầu ban đầu là `Virtual Waiting Room In.docx` và mở rộng bằng luận văn Koopmans (2024). Các ví dụ 5.000 khách và 500 người active trong tài liệu là giả định thiết kế, chưa phải kết quả production. Trạng thái bên dưới được kiểm tra với mã nguồn và báo cáo validation trong repository.

## Đã có bằng chứng trong repository

| Năng lực | Bằng chứng | Giới hạn hiện tại |
| --- | --- | --- |
| FIFO và nhiều API replica | Redis `INCR`, Sorted Set, Lua grant; `WaitingRoomResilienceTests` | Chưa đo flash crowd 5.000 khách |
| Join, reconnect, token và Hold gate | API waiting room, frontend `useWaitingRoom`, `BookingModule` | Gate chỉ áp dụng khi policy khác `Disabled` |
| Giới hạn grant theo giây | Redis budget dùng chung giữa replica | Tốc độ do quản trị viên cấu hình, chưa tự điều chỉnh |
| Monitoring | Prometheus metrics, Grafana và 8 alert rule | Chưa xác nhận vận hành production |
| Benchmark local | Báo cáo bước 9: ba cặp đối chứng hợp lệ; soak 10 phút với 1.000 join | Chưa đủ tải 5.000 join, 1.000 admission hoặc ba replica trên môi trường triển khai |

## WR Phase 10 — Giới hạn lượt admission đồng thời

**Đã triển khai trong mã ở lần đối chiếu này:** migration `016_waiting_room_admission_capacity.sql` thêm `maxConcurrentAdmissions` mặc định 500 vào policy; API quản trị đọc/ghi và audit trường này; Lua grant dùng Sorted Set Redis để đếm các grant chưa dùng còn hiệu lực, dọn lease hết hạn và chỉ cấp lượt khi dưới capacity. Các đường consumed, abandoned, rejected và expired giải phóng slot. Có test tranh chấp 12 request với capacity 2, hai API replica dùng chung capacity 3, và tái cấp sau khi consume/abandon/expiry.

**Tiêu chí nghiệm thu:** build backend sạch; test tích hợp trên Redis/PostgreSQL chạy qua; nhiều replica không cấp quá capacity; FIFO vẫn đúng; khi Redis lỗi không cấp lượt mới. Trạng thái: **mã hoàn tất, test tích hợp chưa chạy được trên máy này vì Docker daemon không hoạt động**.

Capacity này là số **admission grant chưa dùng**, tối đa trong cửa sổ token 2 phút. Nó không phải tổng số người đang ở checkout. Việc tạo Hold giải phóng lease, nên không được ghi `ActiveUsers ≤ Capacity` cho toàn bộ hành trình mua vé.

## WR Phase 11 — Phiên mua vé active và vòng đời slot

Thiết kế trạng thái `Admitted → Active → Completed/Expired/Cancelled` theo từng suất diễn và user. Chốt thời điểm chuyển sang Active khi tạo Hold; gia hạn có giới hạn bằng heartbeat hoặc hoạt động nghiệp vụ; giải phóng đúng một lần khi checkout hoàn tất, hủy Hold, hết TTL hoặc payment hết hạn. Ràng buộc slot với Hold/Order, không tin client heartbeat để giữ slot vô hạn. Dùng Redis Lua để cấp/giải phóng nguyên tử giữa replica và đối soát với dữ liệu PostgreSQL sau restart.

**Đã triển khai trong mã:** grant chuyển sang `Bound` tối đa 60 giây khi gắn Hold intent, sau khi Hold commit chuyển sang `Active` tới đúng hạn Hold. Slot vẫn được tính trong Redis từ lúc grant qua checkout/payment. PostgreSQL lưu `admission_queue_id` trên Hold để controller dựng lại slot trước khi cấp grant sau restart; controller cũng giải phóng slot khi Hold kết thúc. Heartbeat xác nhận quyền sở hữu và deadline, không gia hạn Hold. Kết quả kiểm thử và giới hạn nằm trong [Phase 07](phase-7-waiting-room-active-session.md).

**Tiêu chí nghiệm thu:** test tranh chấp nhiều replica chứng minh `ActiveUsers ≤ Capacity`; test token dùng lặp, mất heartbeat, expiry, hủy, checkout và restart không rò slot hoặc giải phóng slot của phiên khác. Trạng thái: **test tích hợp local đã chạy; browser E2E và tải dài còn mở**.

## WR Phase 12 — Điều tiết động và chống lạm dụng

Dùng p95 Hold, tỷ lệ 429/5xx và tín hiệu pool/DB/worker để tính admission budget theo cửa sổ. Quy định ngưỡng giảm, tăng dần, hysteresis, dữ liệu metric quá cũ và `budget = 0` khi hệ thống suy giảm nghiêm trọng. Lưu quyết định/metric để giải thích từng lần thay đổi. Bổ sung challenge/CAPTCHA phù hợp cho dấu hiệu bot, chính sách nhiều tài khoản và giới hạn tại edge; kiểm tra trực tiếp API không vượt được gate.

**Đã triển khai trong mã:** policy bật `adaptiveEnabled` theo suất diễn; Redis dùng cửa sổ tín hiệu Hold và quyết định budget chung giữa replica, có hysteresis, ngừng cấp khi quyết định cũ hoặc Worker/broker suy giảm. PostgreSQL lưu quyết định và signals để Organizer/Admin tra cứu. Redis hạn chế join/status theo subject/IP; challenge Turnstile có xác minh ở server là tùy chọn, mặc định tắt. Chi tiết trong [Phase 08](phase-8-adaptive-admission.md).

**Tiêu chí nghiệm thu:** fault injection làm budget giảm hoặc dừng, phục hồi tăng dần; tải bình thường không dao động; thử replay, account abuse và bypass API. Trạng thái: **157/157 test backend và frontend lint/build local đã qua; browser/provider thật và tải Phase 09 còn mở**.

## WR Phase 13 — Đo tải, diễn tập sự cố và rollout

Chạy k6 với cùng dữ liệu và hạ tầng cho hai cấu hình Waiting Room Active/Disabled: 5.000 join đồng thời, 1.000 lượt cấp quyền, ba API replica. Thu p50/p95/p99, throughput, error, queue wait, FIFO, oversell, CPU/RAM và số slot active. Diễn tập Redis kill/restart, đứt mạng, controller failover và PostgreSQL suy giảm; lưu log, cấu hình, raw result và ngưỡng pass/fail trước khi chạy. Chỉ bật policy production sau khi các cổng nghiệm thu và rollback thực tế qua.

**Tiêu chí nghiệm thu:** báo cáo tái lập được, không vượt capacity, không oversell, FIFO đúng theo chính sách, không bypass lúc Redis lỗi, độ trễ đạt ngưỡng đã khóa. Trạng thái: **ba cặp 5.000 join/1.000 admission đạt tính đúng nhưng không đạt gate độ trễ**: một Active status p95 619 ms >500 ms và một Active join p95 38,61 s >30 s. Soak 30 phút đạt riêng các gate tính đúng và độ trễ; network fault và rollout còn mở. Không bật policy production từ kết quả local này. [Báo cáo smoke](reports/waiting-room-phase09-20261202.md) và [báo cáo quy mô đích](reports/waiting-room-phase09-scale-20261203.md) ghi số liệu, artifact và giới hạn.

## WR Phase 14 — AI dự báo tải và đề xuất admission

Theo [đặc tả AI dự báo](ai-predictive-admission-spec.md), bổ sung dự báo join/status/Hold theo suất diễn ở các horizon 1, 5 và 15 phút, cảnh báo sớm và đề xuất `targetGrantsPerSecond`. Controller hiện tại vẫn áp dụng giới hạn capacity, tín hiệu sức khỏe, hysteresis và fail-closed trước khi cấp lượt. Thực hiện theo thứ tự dataset/baseline → dự báo ngoại tuyến → Shadow → Advisory → BoundedAuto; mặc định production tắt.

**Tiêu chí nghiệm thu:** dự báo và cảnh báo được so với baseline trên dữ liệu tách theo thời gian; có raw evidence cho cảnh báo giả/bỏ sót, lead time và lỗi dự báo. Đối chứng cùng workload với admission thích ứng hiện tại phải đạt SLO, FIFO, `activeUsers ≤ capacity`, `oversold=0`, fallback khi model/metric lỗi và rollback khi canary lỗi. **Trạng thái: đã có baseline, thu log Shadow, script huấn luyện/nạp model có checksum, đo sai số sau một phút và đường `BoundedAuto` giảm tối đa 20% grant rate khi đủ điều kiện; chế độ này mặc định tắt, chưa có dữ liệu/model đã nghiệm thu hoặc canary production.**

## Nhánh kiến trúc mục tiêu mới — Distributed Virtual Waiting Room (`DVWR-P1` → `DVWR-P10`)

*Đặc tả kỹ thuật đầy đủ từng pha, cấu trúc dữ liệu, giao thức và tiêu chí nghiệm thu xem tại [distributed-waiting-room-roadmap.md](distributed-waiting-room-roadmap.md).*

| Phase mới | Nội dung cốt lõi (theo Koopmans 2024 + TixFlow) | Tiêu chí đóng Phase | Trạng thái |
| --- | --- | --- | --- |
| **DVWR-P1** | Lõi xác định `TixFlow.WaitingRoom.Core`, trọng số `(join_time, ticket_id, node_id)`, ký mật mã `Ticket` & `Pass` | Unit test pass chữ ký/tamper/expiry và thứ tự toàn phần `QueueWeight` | **DONE (17/12/2026 — 20/20 pass)** |
| **DVWR-P2** | Hàng đợi ưu tiên phân tán **QPID** (local queue, cây khung, bảng trọng số lazy update, bỏ return `deleteMin`, bộ đếm non-FIFO) | Hand-made tests pass: $\le 1$ root, bất biến QPID (Eq. 1), chịu thông điệp lệch thứ tự | **DONE (17/12/2026 — 10/10 QPID / 30/30 DVWR pass)** |
| **DVWR-P3** | Xả hàng phân tán bằng **TAG Aggregation** (trigger đồng bộ chỉ chạy ở QPID Root, đếm active/waiting, `deleteMin`, cleanup) | Test xác minh chồng lấn TAG, node lỗi giữa chừng không treo, xả đúng `min(queue, desired - active)` | **DONE (17/12/2026 — 7/7 TAG / 37/37 DVWR pass)** |
| **DVWR-P4** | **Simplified SWIM** (Round-Robin probing, direct broadcast) & **Dynamic Spanning Tree Membership** (kể cả tái tạo xác định khi xung đột `iteration_number`) | Chứng minh 3 bất biến Membership khi thêm/xóa/crash node và xung đột đồng thời | **DONE (17/12/2026 — 48/48 DVWR / 81/81 Release pass; [minh chứng](reports/dvwr-core-phase1-4-evidence-20261217.md))** |
| **DVWR-P5** | **Deterministic Simulation Testing (DST)** bước 1ms: ma trận 27 tổ hợp (100/500/2.500 user × 0/1/5 churn × Target 20/100/INF) + Advanced DST (dropout, interlaced, 5.000–10.000 user) | 0 lỗi bất biến; **Normalized Kendall-Tau $\tau \le 0{,}005$** trên toàn bộ ma trận | **DONE (19/12/2026 — 48/48 SimTests + 81/81 Core/Baseline pass; 290 lượt DST 0 lỗi, Mean $\tau \le 1{,}374\times 10^{-3}$; [minh chứng](reports/dvwr-dst-results.md))** |
| **DVWR-P6** | **Node Runtime HTTP** (`TixFlow.WaitingRoom.Node`), **Interface Sticky Router + Failover Re-queue** trong `TixFlow.Api` (`WaitingRoom:Engine = DistributedQpid`), cập nhật Frontend & Hold Gate | Test tích hợp cụm 3 node + PostgreSQL: kill node giữa chừng vẫn re-queue giữ FIFO, chống bypass Hold, `oversold = 0` | **DONE (19/12/2026 — 91/91 Release tests + 6/6 FE tests & Next 16.4.6 build pass; [minh chứng](reports/dvwr-phase6-runtime-evidence-20261219.md))** |
| **DVWR-P7** | Mở rộng Future Work Ch. 9 & **Điều tiết lưu lượng kiểm soát bằng AI (Cao tải / Thấp tải)**: (7A) Ước lượng vị trí histogram qua TAG + ETA; (7B) Fast-path User Slots khi tải thấp; (7C) AI nhận diện chế độ `HighSurge` / `Normal` / `Low` để tắt/mở `fastPathSlots`, co giãn có biên `desired_user_count` của TAG và điều chỉnh `next_refresh_time` (`Shadow → Advisory → BoundedAuto`) | Giảm sai số ước lượng top-10; tải thấp đi thẳng không ma sát; tải cao chủ động kích hoạt hàng chờ & co hẹp trước khi DB nghẽn; fallback an toàn khi model/metric lỗi | **CHUẨN BỊ TRIỂN KHAI (NEXT)** |
| **DVWR-P8** | **Benchmark Nhanh & Kiểm chứng Số liệu bằng Rust** (`github.com/zegevlier/waitingroom` + Rust async load harness): tái lập nhanh 27 tổ hợp × 1.000 lượt DST và Live 3 / 8 / 16 node (5.000 user, 500 concurrent); chạy đối chiếu chéo với `TixFlow.WaitingRoom.Node` *(có thể chạy sớm/song song)* | Đủ 27.000 lượt DST ($\tau \le 0{,}005$) + 3×3 run Live; bảng đối chiếu **Koopmans (2024) vs Rust Re-run vs TixFlow DVWR** + raw artifacts | **CHƯA BẮT ĐẦU** |
| **DVWR-P9** | **Live Multi-Node Testing TixFlow (3 / 8 / 16 node)** 5.000 user, Chaos kill node, và **Benchmark đối chứng k6** (`Disabled` vs `RedisFifo` vs `DistributedQpid` tĩnh vs `DistributedQpid + AI Control` trên kịch bản Low → Surge → Low) | Raw artifacts tái lập, $\tau_{\text{e2e}} \le 0{,}005$, `oversold = 0`, chứng minh No-SPOF và hiệu quả giảm ma sát thấp tải / chống nghẽn cao tải của AI | **CHƯA BẮT ĐẦU** |
| **DVWR-P10** | Đóng E2E browser, Live AI (20 case), triển khai cụm DVWR lên VPS HTTPS + Grafana metrics + Backup/Restore & Báo cáo KLTN cuối kỳ | Đạt toàn bộ cổng bàn giao KLTN và video demo 8–12 phút có trình diễn node failover sống | **CHƯA BẮT ĐẦU** |

---

## Hướng mở rộng sau nghiệm thu

Randomized pre-queue (xổ số đầu giờ trước thời điểm mở bán), phân mảnh mạng (*network partition tolerance* / quorum cho cụm multi-region) và SSE/WebSocket là lựa chọn sản phẩm mở rộng sau khóa luận. Không triển khai trước khi hoàn tất và đóng cổng `DVWR-P1` → `DVWR-P10`.
