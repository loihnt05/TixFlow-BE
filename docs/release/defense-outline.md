# Nội dung deck bảo vệ — 11 slide

Deck editable được tạo trong chat ở phase 13 và xuất thành [TixFlow-defense.pptx](TixFlow-defense.pptx); nội dung nguồn này nằm trong gói để tiếp tục biên tập. Thời lượng lời dẫn khoảng 10 phút, điều chỉnh theo demo. Không thêm kết quả chưa đo để lấp gate còn mở.

| Slide | Nội dung trên slide | Lời dẫn / nguồn |
|---:|---|---|
| 1 | TixFlow — đặt vé an toàn khi có yêu cầu đồng thời; review candidate | Nêu payment mock và VPS mới setup. Nguồn: thesis-report, phase-13-handover |
| 2 | Không oversell; retry không tạo giao dịch trùng; hoàn tồn/phát hành idempotent | Minh họa khách tranh ghế cuối, timeout/retry và payment đua expiry. Nguồn: phase 5–7 |
| 3 | Next.js/Browser → Nginx → API → PostgreSQL; Worker/RabbitMQ; OIDC/monitoring | PostgreSQL quyết định inventory; sơ đồ rút gọn không thể hiện mọi network. Nguồn: Compose production, diagrams |
| 4 | Hold → payment mock → outbox → inbox/ticket → ACK | Delivery có thể lặp; uniqueness bảo vệ hiệu ứng. Nguồn: phase 7, Orders module |
| 5 | Search → preview → confirm → Booking; fallback | Prepare không giữ tồn; token gắn subject/purpose/expiry. Chưa đánh giá AI thật. Nguồn: phase 11 |
| 6 | Regression / TestServer / HTTP là ba nhóm phép đo | 2 lần lặp ở phase 9; 3 mỗi variant/profile ở phase 10; mixed workload và cùng host. Nguồn: manifests, Summarize-Phase10.py |
| 7 | Biểu đồ phase 9 median p95 theo 100/500/1.000 request | Dữ liệu giây baseline 6,24/14,44/27,44; optimized 3,33/7,38/12,65. Không gọi là production SLA. Nguồn: reference-concurrency.json và concurrency.json |
| 8 | Biểu đồ ramp p95 browse/hold/checkout/callback | Có cải thiện và có tail regression; checkout p99 cũng tăng. Bảng đủ endpoint/p99 trong measured-results. Nguồn: ramp raw/aggregate |
| 9 | 106/106 regression; 18 run smoke/ramp/spike đạt; soak lỗi | Campaign failed, chưa đủ 24 run; chưa kết luận 10.000 VU. Nguồn: TRX, campaign status |
| 10 | Setup VPS đã có; chờ nghiệm thu DNS/TLS/browser/restore | Fixture restore 1,281 s cho 77.935 byte, chưa phải RTO. Nguồn: deployment-integration.json |
| 11 | Demo 10 phút và các gate chốt release | Soak, AI thật, VPS/restore, clean commit+digest, máy sạch+video. Offline fallback chỉ trình bày evidence. Nguồn: demo-script, release-checklist |

Nguồn chi tiết nằm trong speaker notes của từng slide; tài liệu gốc nằm trong thư mục backend của gói ZIP. Biểu đồ là native chart có thể chỉnh sửa, nhưng khi cập nhật dữ liệu phải chạy lại script tổng hợp và sửa cả báo cáo/outline cùng lúc.

## Ghi chú cập nhật nội dung bảo vệ (21/12/2026 — Đóng `DVWR-P1` → `DVWR-P10` Local + Browser E2E 9/9 + Deck 14 Slide mới)

Đã xuất bộ slide bảo vệ DVWR mới gồm **14 slide widescreen** tại [TixFlow-defense-dvwr.pptx](TixFlow-defense-dvwr.pptx) (nhúng trực tiếp 3 biểu đồ benchmark `DVWR-P8`/`P9` và giữ nguyên `TixFlow-defense.pptx` mốc review 25/10 cho script kiểm tra tự động `Verify-Phase13Release.py`), cùng bản thảo Word 6 chương tại `outputs/Bao-cao-KLTN-TixFlow-DVWR-20261221.docx`. Nội dung trọng tâm đã kiểm chứng:
- **Kiến trúc Dual-Engine DVWR (QPID + SWIM + TAG + AI Control):** Không SPOF ở tầng phòng chờ, `Ticket`/`Pass` ký HMAC-SHA256, `JoinTimeHistogram` ước lượng vị trí/ETA qua TAG, **Fast-Path User Slots** lúc thấp tải và `AiTrafficRegulator` có biên an toàn (`HighSurge` / `Normal` / `Low`, `Shadow → Advisory → BoundedAuto`). Nguồn: [distributed-waiting-room-roadmap.md](../distributed-waiting-room-roadmap.md).
- **Kiểm chứng Mô phỏng Xác định & Đối chiếu chéo Rust (`DVWR-P5`, `DVWR-P8`):** 51/51 `SimTests` (290 lượt C# DST tới 10.000 user, $\tau \le 1{,}374\times 10^{-3}$), 27.000 lượt Rust DST khớp Koopmans Bảng 6.1 ($|\Delta\tau|_{\max} = 7{,}08\times 10^{-6}$), và 18/18 lượt Live 3/8/16 node (90.000 user, 0 lỗi, $\tau_{\text{evict,strict}} = 0{,}000$). Nguồn: [dvwr-dst-results.md](../reports/dvwr-dst-results.md), [dvwr-rust-benchmark.md](../reports/dvwr-rust-benchmark.md).
- **Chaos No-SPOF & k6 Đối chứng 4 Biến thể (`DVWR-P9`):** 20/20 lượt Docker `oversold = 0`; giết QPID Root → SWIM phát hiện `4,58 s`, bầu Root mới `15,40 s`; giết Redis → `RedisFifo` chết 100%, `DistributedQpid` hoàn tất `1.000/1.000`; Flash Sale `Hold p50` giảm **50,6×–57,9×**; 3-Pha thấp tải AI cấp `100%` Fast-Path giảm **133×** ma sát chờ (`1.728 ms → 13 ms`). Nguồn: [dvwr-live-benchmark.md](../reports/dvwr-live-benchmark.md).
- **Nghiệm thu Full-Stack, Trình duyệt có Đăng nhập 9/9 Ca & Giám sát (`DVWR-P10` — 20–21/12/2026):** 70/70 DVWR API tests, 51/51 SimTests, 9/9 deploy tests, 28/28 ownership matrix, `docker kill` node failover sống, **9/9 ca trình duyệt Chrome có đăng nhập** (404 không redirect desktop/mobile, OIDC PKCE `S256` + F5, GA DVWR → QR PNG, VIP Reserved `MOCK_DECLINED` → retry, `AUTH-14` cách ly tài khoản, Organizer `/organizer/waiting-room` + Check-in QR + `409` lặp, Admin Dashboard, `verify.sql = 0`), 14 panel Grafana, 17 rule Prometheus, 62 paths trong [openapi.json](openapi.json). Nguồn: [dvwr-phase10-acceptance-evidence-20261220.md](../reports/dvwr-phase10-acceptance-evidence-20261220.md), [dvwr-browser-e2e-evidence-20261221.md](../reports/dvwr-browser-e2e-evidence-20261221.md).
- **Trung thực 3 cổng ngoài hạ tầng local còn mở:** `OPENAI_API_KEY` chấm 20 ca AI thật (`G2`), deploy VPS HTTPS + diễn tập Restore đo RTO/RPO thật (`G3`/`G4`), và quay video 8–12 phút + điền bìa mẫu Word trường (`G6`/`G7`).