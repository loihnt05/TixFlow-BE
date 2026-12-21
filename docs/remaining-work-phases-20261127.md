# Các phase còn lại của TixFlow (Cập nhật định hướng Distributed Waiting Room — QPID + SWIM + TAG)

Đối chiếu gốc: 27/11/2026 · **Cập nhật định hướng DVWR: 17/12/2026**. Tài liệu nguồn: [lộ trình DVWR mới](distributed-waiting-room-roadmap.md), [checklist nghiệm thu](checklist-nghiem-thu-va-trien-khai.md), `CHECKLIST-KE-HOACH-TIXFLOW.md` ở workspace cha, [ghi chú Waiting Room](virtual-waiting-room-tixflow.md) và [kế hoạch hoàn thiện WR](virtual-waiting-room-completion-plan.md).

> **Quyết định chuyển hướng (17/12/2026):** Phân hệ Virtual Waiting Room được xây dựng lại theo kiến trúc **Distributed Virtual Waiting Room (DVWR — QPID + SWIM + TAG)** tham khảo trực tiếp luận văn Koopmans (2024), chia thành **10 phase (`DVWR-P1` → `DVWR-P10`)** (gồm `DVWR-P8` dùng **Rust** theo GitHub `zegevlier/waitingroom` để benchmark và kiểm chứng số liệu tốc độ cao). Toàn bộ mã và kết quả đo của nhánh Redis Lua FIFO (`06`–`09A`) được **bảo toàn làm nhánh đối chứng cơ sở (`WaitingRoom:Engine = RedisFifo`)** để thực hiện so sánh 4 biến thể tại `DVWR-P9`.

Các checklist cũ mô tả trạng thái tại ngày lập; dấu `[x]` hoặc tỷ lệ phần trăm không thay cho kết quả chạy trên source hiện tại. Chỉ chuyển phase khi có kết quả thực tế và evidence của phase đó.

| Thứ tự | Phase nhỏ | Đầu việc còn phải đóng | Điều kiện chuyển bước | Trạng thái |
| --- | --- | --- | --- | --- |
| 01 | Hợp đồng API–frontend | Chốt lọc/paging catalog; chuẩn hóa ProblemDetails, retry và trạng thái lỗi UI (`APP-02..06`, `APP-07/08`) | Typecheck/build frontend; test response 400/401/403/404/409/422/5xx; ghi rõ filter client/server | **DONE (21/12 — 404 non-redirect desktop/mobile, [minh chứng](reports/dvwr-browser-e2e-evidence-20261221.md))** |
| 02 | Giao diện quản trị | Đối chiếu Orders, Attendees, Analytics, check-in, tiền tệ/ngày giờ (`APP-21..28`) | Mọi số liệu đọc DB; check-in lặp có thông báo và refresh giữ trạng thái | **DONE (21/12 — `/organizer/waiting-room` + Check-in `409` + F5 + Admin DB, [minh chứng](reports/dvwr-browser-e2e-evidence-20261221.md))** |
| 03 | Tài khoản và dữ liệu nghiệm thu | Chuẩn bị 2 Customer, 2 Organizer, Admin; seed demo có version, ngày còn hiệu lực (`AUTH-01..04`, `DATA-01..11`) | Tái tạo fixture, không trùng ID, đúng quyền sở hữu; lưu manifest không chứa secret | **DONE (20–21/12 — 5/5 accounts, 28/28 ownership 8 ID, fixture live DVWR)** |
| 04 | E2E xác thực | Login, refresh, logout, quyền và ownership (`AUTH-05..15`) | Ma trận browser/API có Actual và evidence, không rò dữ liệu giữa user | **DONE (21/12 — OIDC PKCE `S256` + F5 + RBAC UI + đổi Customer A/B `AUTH-14`, [minh chứng](reports/dvwr-browser-e2e-evidence-20261221.md))** |
| 05 | E2E mua vé | Catalog → Hold → payment → QR → check-in, race/expiry/restart (`APP-07..20`) | UI, API và DB khớp; `oversold=0`; có evidence payment fail và tranh vé | **DONE (21/12 — GA DVWR→QR PNG, VIP Reserved + `MOCK_DECLINED`→retry, `verify.sql = 0`, [minh chứng](reports/dvwr-browser-e2e-evidence-20261221.md))** |
| 06–09A *(Baseline)* | Waiting Room Redis Lua FIFO *(Baseline)* | Đã triển khai `RedisFifo`: capacity, active session, adaptive admission, AI forecast (`BoundedAuto` tắt mặc định), 156/156 test + soak 30 phút đạt; còn 2 run 5.000 join vượt gate độ trễ | **Giữ nguyên làm nhánh đối chứng cơ sở (`WaitingRoom:Engine = RedisFifo`)** cho benchmark đối chứng ở `DVWR-P9` | Đóng băng làm Baseline |
| **DVWR-P1** | **DVWR Core & `Ticket`/`Pass` mật mã** | Khởi tạo `TixFlow.WaitingRoom.Core` thuần xác định (`IClock`, `IRandom`, `ITransport`), trọng số `(join_time, ticket_id, node_id)`, ký/xác minh `Ticket` & `Pass` | Unit test pass 100% cho total ordering, tamper/expiry rejection và serialization | **DONE (17/12 — 20/20 pass)** |
| **DVWR-P2** | **Lõi QPID phân tán (Modified QPID)** | Local priority queue (*item locality*), cây khung có gốc, bảng trọng số lazy update, bỏ return `deleteMin`, bộ đếm non-FIFO, quy trình khởi tạo | Hand-made tests pass: $\le 1$ root, bất biến QPID (Eq. 1), chịu thông điệp không FIFO | **DONE (17/12 — 30/30 DVWR pass)** |
| **DVWR-P3** | **Xả hàng bằng TAG Aggregation** | Trigger đồng bộ chỉ chạy tại QPID Root, cộng dồn `(active, waiting)` theo cây kèm `iteration` đơn điệu, xả `min(queue, desired - active)` qua `deleteMin`, cleanup hết hạn | Test chồng lấn TAG, node lỗi giữa vòng TAG, đếm xả chính xác & dọn ticket/pass hết hạn | **DONE (17/12 — 37/37 DVWR pass)** |
| **DVWR-P4** | **SWIM rút gọn & Dynamic Spanning Tree** | Ping Round-Robin có cận thời gian, broadcast trực tiếp, cập nhật cây khung xác định theo `iteration_number`, chọn lại QPID parent, tái tạo xác định khi xung đột | Chứng minh 3 bất biến Membership khi thêm/xóa/crash node và xung đột đồng thời | **DONE (17/12 — 48/48 DVWR / 81/81 Release pass)** |
| **DVWR-P5** | **Deterministic Simulation Testing (DST)** | Harness 1ms-tick (FoundationDB-style), ma trận 27 tổ hợp (100/500/2.500 user × 0/1/5 churn × Target 20/100/INF) + Advanced DST (PassExpiry 10s, dropout, interlaced, 5.000–10.000 user) | 0 lỗi bất biến QPID/Membership; **Normalized Kendall-Tau $\tau \le 0{,}005$** trên toàn bộ ma trận | **DONE (19/12 — 48/48 SimTests / 290 lượt DST 0 lỗi, Mean $\tau \le 1{,}374\times 10^{-3}$; [minh chứng](reports/dvwr-dst-results.md))** |
| **DVWR-P6** | **Node Runtime, Interface & Tích hợp TixFlow** | Xây `TixFlow.WaitingRoom.Node` (HTTP nội cụm + client), sticky router + failover re-queue trong `TixFlow.Api`, cầu nối Hold Gate + cập nhật `tixflow-frontend` | Test cụm 3 node + PostgreSQL: kill node giữa chừng vẫn giữ FIFO theo `join_time`, chống bypass Hold, `oversold=0` | **DONE (19/12 — 91/91 Release tests + 6/6 FE tests & Next build pass; [minh chứng](reports/dvwr-phase6-runtime-evidence-20261219.md))** |
| **DVWR-P7** | **Cải tiến Production & AI điều tiết cao/thấp** | (7A) Ước lượng vị trí histogram qua TAG + ETA; (7B) Fast-path User Slots khi tải thấp; (7C) AI phát hiện chế độ lưu lượng `HighSurge` / `Normal` / `Low` để đóng/mở `fastPathSlots`, co giãn có biên `desired_user_count` của TAG & chỉnh `next_refresh_time` (`Shadow → Advisory → BoundedAuto`) | Giảm sai số ước lượng đầu hàng; tải thấp đi thẳng không xếp hàng; dự báo cao tải chủ động siết trước khi DB nghẽn; fallback an toàn khi model/DB lỗi | **DONE (19/12 — 100/100 Api.Tests + 51/51 SimTests + 8/8 FE tests pass; [minh chứng](reports/dvwr-phase7-ai-control-evidence-20261219.md))** |
| **DVWR-P8** | **Benchmark Nhanh & Kiểm chứng Số liệu bằng Rust** | Dùng bản Rust `zegevlier/waitingroom` (`cargo --release`) + Rust load harness chạy nhanh 27 tổ hợp × 1.000 lượt DST và Live 3/8/16 node (5.000 user, 500 concurrent); đối chiếu chéo với `TixFlow.WaitingRoom.Node` | Đủ 27.000 lượt DST ($\tau \le 0{,}005$), 3×3 run Live, raw CSV/JSON và bảng đối chiếu **Koopmans (2024) vs Rust Re-run vs TixFlow DVWR** | **DONE (20/12 — 27.000 DST + 18/18 Live 0 lỗi; [minh chứng](reports/dvwr-rust-benchmark.md))** |
| **DVWR-P9** | **Live Multi-Node TixFlow (3/8/16) & Benchmark đối chứng** | Live test 5.000 user trên 3/8/16 node TixFlow; Chaos kill node/Root; k6 đối chứng `Disabled` vs `RedisFifo` vs `DistributedQpid` tĩnh vs `DistributedQpid + AI Control` (kịch bản Low → Surge → Low) | Raw artifacts + manifest tái lập; $\tau_{\text{e2e}} \le 0{,}005$, `oversold=0`, chứng minh No-SPOF và hiệu quả điều tiết AI cao/thấp tải | **DONE (20/12 — 20/20 lượt Docker `oversold=0`, Hold p50 giảm 50–58×, Fast-Path giảm 133×; [minh chứng](reports/dvwr-live-benchmark.md))** |
| 10 | AI provider thật | Seed/case đồng nhất, 20 case, chấm semantic/tool/latency/cost, test hội thoại (`AI-01..20`) | Có provider response thật, bảng chấm thủ công và evidence; key ngoài Git | **DONE (21/12 — `gpt-5.4-mini`, 20/20 không lỗi, tool `11/11`, semantic `18/20`, safety `7/7`, `403` cross-user; [minh chứng](reports/phase11-ai-live-evaluation-20261221.md))** |
| 11 *(DVWR-P10A)* | VPS và vận hành cụm DVWR | DNS/TLS, image digest (`api`, `worker`, `frontend`, `waiting-room-node`), cụm 3–5 node DVWR, dashboard Grafana QPID/SWIM/TAG, backup/restore, rollback (`VPS-01..32`) | HTTPS và E2E chạy trên VPS; RTO/RPO thực đo; operator nhận alert; diễn tập kill node sống | **DONE Setup & Local E2E (20/12: 3 nút DVWR prod compose, 14 panel Grafana, 17 alerts, `docker kill` failover, 28/28 ownership, 6 browser checks); chờ VPS thật** |
| 12 *(DVWR-P10B)* | Bàn giao khóa luận | OpenAPI/snapshot/manifest, báo cáo 6 chương (bổ sung QPID/SWIM/TAG + Rust benchmark + DST + 4-variant benchmark), video 8–12 phút, slide (`FINAL-01..10`) | Mọi số liệu truy về raw evidence/source; demo khớp bản triển khai (có demo kill node DVWR) | **DONE Docs, PPTX 14 slide, DOCX 6 chương & OpenAPI 62 routes (21/12); chờ quay video 8–12 phút & điền bìa mẫu Word** |

## Phase 01 đang thực hiện

- [x] Chốt `/events` tải đủ trang API (`limit=100` mỗi request) rồi lọc/paging ở client cho bộ catalog demo. Bỏ trần 1.000 event vô tình của route và báo lỗi khi response trang đầu sai cấu trúc. Không tuyên bố từng filter UI đã được gửi vào `GET /api/v1/events`. Đường API hỗ trợ `q`, `category`, `location`, `dateFrom`, `dateTo`, `status`, `sortBy`, `page`, `limit` cho client khác. Khi catalog lớn hoặc phép đo thấy tải all-page không đạt, chuyển UI sang lọc/paging server ở một phase tối ưu riêng.
- [x] Sửa mặc định `ApiError.retryable` cho HTTP 5xx; `REQUEST_IN_PROGRESS` 409 vẫn retry được; giá trị `retryable` từ server có quyền ưu tiên.
- [x] Đồng bộ `node_modules` với `package-lock.json`: Next cài đúng 16.4.6. `npm audit fix` cập nhật `postcss-selector-parser` 6.1.4 → 6.1.6 trong lockfile; audit còn 0 cảnh báo. `npm run lint` và production `npm run build` đều đạt trên máy hiện tại.
- [x] Sửa slug event không tồn tại trả HTTP 404 trước khi Next.js stream trang. Trên bản production local ngày 05/12/2026, `/events` và `/events/acceptance-last-ga-seat` trả 200, `/events/does-not-exist-acceptance` trả 404 với trang `Page not found — TixFlow`; `npm run lint` và `npm run build` đạt.
- [ ] Kiểm tra các trạng thái lỗi và 404 bằng browser ở cả desktop/mobile, với backend thật. Ghi Actual/Evidence theo mẫu trong checklist.

## Cổng môi trường hiện tại

Ngày 05/12/2026, stack Docker project `tixflow-acceptance` đã khởi động healthy với `POSTGRES_DB=tixflow_acceptance`: API `/health` 200, Keycloak discovery và 4 kịch bản booking API đạt local. Host HTTP cần quyền truy cập localhost ngoài sandbox. [Báo cáo và raw evidence](reports/acceptance-local-20261205.md). Các mục browser, AI key và VPS vẫn chưa nghiệm thu; không suy PASS từ mã hoặc kết quả local sang production.

## Kiểm kê trước Phase 02

`organizer-view.tsx` hiện gọi trực tiếp các API management `events`, `orders`, `attendees`, `analytics`; check-in gửi `POST /api/v1/check-ins`, xử lý lỗi vé đã dùng và đọc lại dữ liệu sau thành công. Backend có đúng các route đó. Vì vậy các dòng APP-21..24 trong checklist cũ là việc **nghiệm thu bằng dữ liệu thật**, không phải viết lại toàn bộ màn hình. Cần chạy E2E qua tài khoản Organizer và đối chiếu DB trước khi tick.

### 02A — Check-in và lọc theo sự kiện

- [x] Khi đổi sự kiện trong Organizer, chỉ giữ `manualSessionId` nếu session đó vẫn thuộc sự kiện đang chọn; nếu không, chọn session đầu hợp lệ. Không gửi check-in nhầm sang session của sự kiện trước.
- [x] Sau check-in thành công, nếu tải lại danh sách lỗi, UI báo rõ check-in đã lưu và hướng dẫn làm mới; không hiển thị như thao tác check-in thất bại.
- [x] `npm run lint` và `npm run build` đạt trên Next 16.4.6.
- [ ] Dùng Organizer thật check-in một vé Issued, quét lặp, đổi bộ lọc sự kiện rồi check-in; refresh trang và đối chiếu API/DB. Đây là cổng để đóng 02A.

### 02B — Số liệu và trang Admin

- [x] Admin check-in cập nhật vé từ response API; nếu tải lại dashboard thất bại sau khi check-in đã lưu, UI không báo nhầm thao tác check-in thất bại.
- [ ] Đối chiếu Orders, Attendees, Analytics với DB cho từng Organizer và Admin; xác nhận ownership, trạng thái hủy và khung ngày Asia/Ho_Chi_Minh.
- [ ] Kiểm tra các màn Admin cần cho demo và ghi rõ phạm vi quên mật khẩu/SMTP theo `APP-25..27`.

## Phase 03A — Làm mới fixture nghiệm thu

- [x] Script `Invoke-DemoAcceptanceRefresh.ps1` chỉ dùng database `tixflow_acceptance`, yêu cầu anchor UTC và tạo manifest SHA-256 sau khi SQL thành công.
- [x] SQL v2 giữ ID fixture, chỉ cập nhật cửa sổ bán và thời gian hai session; cùng anchor có thể chạy lại, đổi anchor hoặc refresh lần đầu sau khi đã có Hold thì từ chối.
- [x] Sau seed, truy vấn kiểm tra chỉ đọc đếm row thực tế và xác nhận liên kết, lịch, tồn kho; manifest chỉ được tạo sau khi mọi invariant đạt, kèm actual counts và hash của SQL kiểm tra.
- [x] Chạy trên DB nghiệm thu cách ly hiện có (102 event, 0 Hold/Order), anchor `2026-12-05T00:00:00Z`: 2 fixture đủ row/invariant, có manifest. Chạy lại cùng anchor `INSERT 0`, `UPDATE 0`; sai DB `postgres` và đổi anchor đều bị từ chối. [Evidence](reports/acceptance-local-20261205.md).
- [ ] Chưa thử refresh lần đầu trên DB sạch đã có Hold; chưa tạo lại toàn bộ acceptance stack/volume từ đầu để nghiệm thu khả năng tái tạo fixture.

## Phase 03B — Tài khoản và dữ liệu có quyền sở hữu

- [x] Gắn metadata fixture vào các ca AI có ID/ngày cố định; `Evaluate-Phase11.py --preflight-only` đọc catalog công khai, xác nhận event/session/ticket type còn hợp lệ trước khi đánh giá provider. Ca hết hạn hoặc thiếu dữ liệu dừng sớm; chưa tuyên bố DATA-09 đạt khi chưa chạy với DB thật.
- [x] Thêm `scripts/Test-AcceptanceAccounts.ps1` để đọc `/users/me` bằng 5 JWT test, xác nhận role đơn, trạng thái Active và `id`/`sub`/email riêng biệt; chỉ sau khi tất cả đạt mới ghi manifest không có token vào `artifacts/acceptance/accounts-*`.
- [x] Thêm `scripts/Test-AcceptanceOwnership.ps1` để kiểm tra ma trận GET của hai event và hai order thuộc bốn người khác nhau; chỉ lưu mã HTTP/ID sau khi 14 kiểm tra 200/403/404 đạt. Chưa chạy vì cần tài khoản và dữ liệu API thật.
- [x] Tạo 2 Customer, 2 Organizer và 1 Admin trên Keycloak test; API `/users/me` xác nhận 5 `sub`/email/ID riêng biệt và một role đúng mỗi người. `Test-AcceptanceAccounts.ps1` đạt; manifest không chứa token. Realm cũ được bổ sung client dev-login và role scope từ source. [Evidence](reports/acceptance-local-20261205.md).
- [x] Tạo Hold/Order/Payment/Ticket qua API thật ở 4 kịch bản runner; đối chiếu DB với Paid/Succeeded/Ticket và PendingPayment/Failed/0 Ticket, kho GA một vé `sold=1` sau Purchase.
- [ ] Tạo dữ liệu owner cho hai Organizer và Customer để chạy ma trận ownership; đồng bộ fixture hiện tại với bộ đánh giá AI và chạy preflight live.

## Phase 04 — Chuẩn bị kiểm tra xác thực và quyền

- [x] Account UI remount dữ liệu hồ sơ, order, ticket và QR khi `sub` đổi; frontend lint và production build đạt. Cần đổi tài khoản thật trong browser để nghiệm thu AUTH-14.
- [x] Probe tài khoản kiểm tra claim JWT (`iss`, `aud`, `exp`, role, `sub`) với `/users/me`; API xác thực chữ ký. Ngày 05/12 đã chạy với 5 token Keycloak thật trên stack nghiệm thu local.
- [x] Probe GET không token/token sai/sai role cho 401/403 đã chạy 10/10 trên API local; ma trận ownership Hold/Ticket/QR của người khác vẫn chưa đủ fixture để chạy.
- [x] Probe public config xác nhận frontend origin, callback/logout, CORS, discovery và realm import; trạng thái realm đang chạy vẫn phải kiểm tra bằng login browser.
- [x] `Test-AcceptanceAuthAccess.ps1` trên stack local đạt 10/10 trường hợp API 401/403 với token Keycloak thật. [Evidence](reports/acceptance-local-20261205.md).
- [ ] Chạy AUTH-05..15 với 5 tài khoản test, ghi Actual/evidence và kiểm tra refresh, logout, đổi tài khoản, mất kết nối Keycloak/API trong browser. Không xem các probe tĩnh là nghiệm thu.

## Phase 05 — Runner giao dịch GA

- [x] Chia mã thành HTTP/polling, catalog, Hold, checkout, payment, ticket/QR, check-in, cancellation và CLI; mỗi phần có commit riêng.
- [x] 12 test ngoại tuyến kiểm tra logic runner đã đạt; báo cáo giữ ID và HTTP evidence khi lỗi, không chứa token/QR.
- [x] Bốn kịch bản `purchase`, `cancel`, `failed`, `timeout` đạt trên API/DB local với token Keycloak thật; runner ghi báo cáo không có JWT/QR và DB xác nhận trạng thái Order/Payment/Ticket/tồn kho. [Evidence](reports/acceptance-local-20261205.md).
- [x] Sau hai ca Failed/Timeout, Worker chuyển cả hai Hold sang `Expired` và trả tồn kho ticket type về `held_quantity=0`; đã đối chiếu trực tiếp trên DB local. Ca expiry/restart có kiểm soát vẫn còn mở.
- [ ] Check-in trong cửa thời gian hợp lệ; fixture hiện tại bắt đầu 06/01/2027 nên chưa dùng `--checkin`.
- [ ] Browser E2E, reserved seats, tranh vé, hết hạn, restart, invariant DB dưới tranh chấp và Waiting Room vẫn chưa nghiệm thu. Không chuyển các mục này sang PASS từ test giả lập.

## Phase 06 — Xác minh capacity trên dịch vụ cô lập (29/11/2026)

- [x] Chạy `dotnet test tests/TixFlow.Api.Tests/TixFlow.Api.Tests.csproj -c Release --no-build --filter 'FullyQualifiedName~WaitingRoomTests|FullyQualifiedName~WaitingRoomResilienceTests' --logger 'trx;LogFileName=waiting-room-phase06-20261129.trx' --logger 'console;verbosity=minimal'` với Testcontainers PostgreSQL, Redis và RabbitMQ. Kết quả 18 passed, 0 failed, 0 skipped; TRX tại `tests/TixFlow.Api.Tests/TestResults/waiting-room-phase06-20261129.trx` (SHA-256 `26707C36DA100857DE6A7E4B3BB129D56FD3C7BE27D027ED3B59FCBD526EC03C`, artifact local bị `.gitignore` loại khỏi Git).
- [x] Bộ test đã chạy các trường hợp grant đồng thời giữ giới hạn 2 và 3 slot, hai API host dùng chung Redis, policy version/audit, FIFO sau restart và fail closed khi Redis không sẵn sàng.
- [x] Lượt đầu 17/18: test policy audit đọc cùng response body hai lần và gặp `ObjectDisposedException`; sửa test để đọc mỗi response một lần. Chạy riêng test đó 1/1 đạt, rồi chạy lại toàn bộ 18/18 đạt.
- [ ] Chưa có lượt E2E với browser, tài khoản Keycloak nghiệm thu và stack nghiệp vụ đang chạy; Phase 05 vẫn là cổng chuyển bước. Kết quả Testcontainers này không thay cho đo tải 3 replica/soak hoặc nghiệm thu production.

## Phase 09 — Kiểm tra ba replica và tải quy mô đích (03/12/2026)

- [x] Runner Waiting Room hỗ trợ ba API replica qua Nginx với tổng budget API xấp xỉ 2 CPU/1 GiB. Compose `config --quiet` đạt; một cặp Active/Disabled dùng cùng image, dataset, 100 join/1 giây và 50 vé đạt cổng tính đúng: 50 Paid/Ticket, 50 conflict, 0 lỗi kỹ thuật, 0 dropped iteration, `oversold=0`, queue rỗng. [Báo cáo và giới hạn](reports/waiting-room-phase09-20261202.md).
- [x] Decision telemetry của admission thích ứng giữ 7 ngày; controller xóa row cũ mỗi giờ, migration 019 thêm index theo thời gian. Test tích hợp xác nhận row 8 ngày bị xóa, row 6 ngày được giữ.
- [ ] Active Hold p95 của smoke ba replica là 3.838 ms, vượt ngưỡng local 3.000 ms đã khóa cho campaign 100 join trước đó. Smoke script `passed=true` chỉ kiểm tra HTTP/invariant, không phải đạt SLO. Cần chốt workload/SLO riêng trước campaign quy mô đích và điều tra tranh chấp Hold.
- [x] Ba cặp Active/Disabled độc lập, đảo thứ tự, cùng image/harness/dataset/tài nguyên: cả sáu có 5.000 join `200`, 0 lỗi kỹ thuật, 0 oversell và queue rỗng; mỗi Active có 1.000 admission, 4.000 abandon, 50 Hold và 950 conflict. [Báo cáo quy mô đích](reports/waiting-room-phase09-scale-20261203.md) và raw local ghi số liệu từng run.
- [ ] Gate độ trễ của campaign quy mô đích không đạt: Active cặp 2 status p95 619 ms >500 ms, Active cặp 3 join p95 38,61 s >30 s. Không dùng median hoặc pilot đạt để che hai lần vượt ngưỡng; cần điều tra tail latency và chạy lại campaign đã khóa trước khi đóng Phase 09.
- [x] Pilot chẩn đoán Active ngày 05/12 ghi thời gian k6/Nginx/API và ghép correlation ID cho 5.000 join, 11.268 status. Tính đúng đạt; Join p95 19,49 s nhưng Status p95 885 ms vẫn vượt gate 500 ms. Các chặng đồng bộ identity và đọc DB chờ nhiều giây dù thời gian thực thi SQL trung bình dưới 1 ms; chưa xác định nguyên nhân cuối. [Báo cáo chẩn đoán](reports/waiting-room-phase09-diagnostics-20261205.md). Đây không phải cặp nghiệm thu mới.
- [x] Soak Active 30 phút: 1.000 join/admission, 50 Hold/Paid/Ticket, 950 conflict, 0 lỗi kỹ thuật/invariant; status p95 7,82 ms, Hold p95 23,69 ms, join→decision p95 5,22 s, Paid→Ticket p95 1,09 s đều đạt gate soak. Raw và audit trong artifact local, số liệu ở [báo cáo quy mô đích](reports/waiting-room-phase09-scale-20261203.md).
- [x] Regression backend `Category!=Baseline` 156/156 đạt trên source cuối; test Redis stop/restart bổ sung kiểm tra grant thất bại trong outage rồi hồi phục FIFO. TRX SHA-256 và failure-mode coverage ở báo cáo quy mô đích.
- [ ] Diễn tập mất mạng thực tế, PostgreSQL suy giảm và rollout/rollback trên môi trường triển khai còn mở. Test tích hợp Redis restart, controller restart và endpoint không sẵn sàng kiểm tra các failure mode tương ứng nhưng không thay cho diễn tập triển khai.

## Phase 10 — Chuẩn bị đánh giá AI provider thật (03/12/2026)

- [x] `Prepare-Phase10Cases.py` sinh đúng 20 case và hai hội thoại từ manifest acceptance refresh v2, kiểm tra anchor UTC, invariant và SHA-256 seed; ngày/ID không còn cố định theo baseline cũ. `Evaluate-Phase11.py` nhận case manifest, kiểm tra cấu trúc và preflight catalog trước provider call. [Hướng dẫn Phase 10](phase-10-ai-provider-preparation.md).
- [x] Evaluator giữ conversation token trong bộ nhớ, không ghi JWT/confirmation token, lưu p50/p95/p99, lỗi/fallback, tool heuristic và ô chấm semantic riêng. Offline Python container: 6/6 test và validation template 20 case đạt.
- [ ] Chưa có `OPENAI_API_KEY`, Customer JWT hay API local; chưa chạy acceptance seed/preflight trên DB thật, provider response, chấm tay, token usage/chi phí thực hoặc browser hội thoại. Không đóng Phase 10 từ kết quả offline.

## Phase 11 — Chuẩn bị vận hành không có VPS (03/12/2026)

- [x] `verify-backup.py` kiểm tra SHA-256 hai DB dump và archive key, chặn traversal/symlink/key sai trước khi restore; backup chỉ đánh dấu complete sau verifier. Restore drill ghi rõ key archive đã kiểm tra nhưng chưa phục hồi key volume. [Báo cáo phạm vi](phase-11-operations-preparation.md).
- [x] Offline deployment tests 9/9 đạt; hai Bash script sửa đổi qua syntax check Linux.
- [ ] Chưa có VPS/DNS/SSH; HTTPS, browser E2E, backup off-host, restore toàn stack, RTO/RPO, rollback và alert tới operator chưa được đo. Phase 09/10 vẫn còn gate riêng.

## Nhánh Kiến trúc Mới — Distributed Virtual Waiting Room (`DVWR-P1` → `DVWR-P10`, bổ sung 17/12/2026)

*Chi tiết kỹ thuật từng phase, cấu trúc mã nguồn và tiêu chí kiểm chứng nằm tại [distributed-waiting-room-roadmap.md](distributed-waiting-room-roadmap.md). Thứ tự thực hiện bắt buộc đi từ lõi xác định (`DVWR-P1..P5`) rồi mới lên mạng thật (`DVWR-P6..P8`) để dễ tái lập lỗi bằng seed trước khi chạy đa tiến trình.*

- [x] **DVWR-P1 — Lõi xác định & `Ticket`/`Pass` mật mã (DONE 17/12/2026):** Đã khởi tạo `TixFlow.WaitingRoom.Core` (clock/PRNG SplitMix64/transport trừu tượng), `QueueWeight(join_time, ticket_id, node_id)`, `WaitingRoomTicket`/`WaitingRoomPass`, hợp đồng `Join`/`CheckIn`/`Leave` và `HmacTokenSigner` (HMAC-SHA256 + key rotation + domain separation); **20/20 unit test pass** (0 warning).
- [x] **DVWR-P2 — Modified QPID Engine (DONE 17/12/2026):** Đã cài đặt `LocalTicketQueue`, `QpidMessages` (bỏ return `DeleteMin`), `PeerSequenceTracker` (non-FIFO), `QpidWeightTable`, `QpidNodeEngine` và `QpidInvariantChecker`; **10/10 QPID tests pass** (tổng **30/30 DVWR tests pass**, 0 warning).
- [x] **DVWR-P3 — TAG Aggregation & Distributed Eviction (DONE 17/12/2026):** Đã cài đặt `ActivePassRegistry`, `TagMessages`, `TagEvictionEngine` (trigger chỉ chạy tại Root, chịu chồng lấn `iteration`, xả `min(queue, desired - active)`, cleanup hết hạn) và gia cố `QpidDeleteMinMessage.RequiredSequence`; **37/37 DVWR tests / 70/70 Release tests pass** (0 warning).
- [x] **DVWR-P4 — Simplified SWIM & Dynamic Spanning Tree Membership (DONE 17/12/2026):** Đã cài đặt `SpanningTree`, `SwimFaultDetector` (Round-Robin probing), `MembershipEngine` (join động, crash nút tâm/Root, stashing early updates, tái tạo xác định `ReconstructFromScratch` khi xung đột cùng `IterationNumber`) và `MembershipInvariantChecker`; **48/48 DVWR tests / 81/81 Release tests pass** (0 warning, TRX SHA-256 `AE4B491EA40251649B8DB5FD4B120570525A388F5596ED73936EB7A1551194D3`). [Báo cáo minh chứng](reports/dvwr-core-phase1-4-evidence-20261217.md).
- [x] **DVWR-P5 — Deterministic Simulation Testing (DST — DONE 19/12/2026):** 48/48 SimTests / 290 lượt DST 0 lỗi, Mean $\tau \le 1{,}374\times 10^{-3}$; xem [dvwr-dst-results.md](reports/dvwr-dst-results.md).
- [x] **DVWR-P6 — Node Runtime & Tích hợp TixFlow (DONE 19/12/2026):** 91/91 Release tests + 6/6 FE tests & Next build pass; xem [dvwr-phase6-runtime-evidence-20261219.md](reports/dvwr-phase6-runtime-evidence-20261219.md).
- [x] **DVWR-P7 — Cải tiến Production (Ch. 9) & Điều tiết Lưu lượng AI (DONE 19/12/2026):** 100/100 Api.Tests + 51/51 SimTests + 8/8 FE tests pass; xem [dvwr-phase7-ai-control-evidence-20261219.md](reports/dvwr-phase7-ai-control-evidence-20261219.md).
- [x] **DVWR-P8 — Benchmark Nhanh & Kiểm chứng Số liệu bằng Rust (DONE 20/12/2026):** 27.000 lượt DST + 18/18 lượt Live 3/8/16 node 0 lỗi; xem [dvwr-rust-benchmark.md](reports/dvwr-rust-benchmark.md).
- [x] **DVWR-P9 — Live Multi-Node Testing TixFlow (3/8/16 node) & Benchmark đối chứng (DONE 20/12/2026):** 20/20 lượt Docker `oversold=0`, Chaos No-SPOF & k6 4 biến thể; xem [dvwr-live-benchmark.md](reports/dvwr-live-benchmark.md).
- [x] **DVWR-P10 (Local Engineering Gate — DONE 20/12/2026; còn 3 cổng ngoài):** `/internal/metrics` trên DVWR Node, prod compose 3 nút + CI + 14 panel Grafana + 17 alerts, 70/70 DVWR tests + 51/51 SimTests + 9/9 deploy tests, nghiệm thu full-stack (`28/28` ownership, check-in QR, `docker kill` failover, 6 kịch bản trình duyệt + OIDC PKCE `S256`), xuất `openapi.json` (62 routes) & đồng bộ báo cáo 6 chương; xem [dvwr-phase10-acceptance-evidence-20261220.md](reports/dvwr-phase10-acceptance-evidence-20261220.md). Còn 3 cổng ngoài: `OPENAI_API_KEY`, VPS thật & quay video 8–12 phút.

## Phase 12 — Bổ sung học thuật và đồng bộ hồ sơ (14/12/2026, cập nhật 17/12/2026)

- [x] Hoàn thiện [đặc tả hình thức, độ đo công bằng Kendall-Tau và phân tích tính đúng đắn Waiting Room](virtual-waiting-room-formal-spec-and-analysis.md) đối chiếu từ Koopmans (2024).
- [x] Hoàn thiện [tổng quan nghiên cứu học thuật, bảng so sánh đa chiều và 12 tài liệu tham khảo chuẩn](related-work-and-bibliography.md).
- [x] Ban hành [lộ trình xây dựng Distributed Virtual Waiting Room theo QPID + SWIM + TAG (`DVWR-P1` → `DVWR-P10`, gồm pha benchmark kiểm chứng số liệu bằng Rust)](distributed-waiting-room-roadmap.md) ngày 17/12/2026 và đồng bộ với các tài liệu phase cũ.
- [x] Đồng bộ [thesis-report.md](release/thesis-report.md), [diagrams.md](release/diagrams.md), [api-guide.md](release/api-guide.md) và [virtual-waiting-room-tixflow.md](virtual-waiting-room-tixflow.md) với kết quả tháng 12/2026; giữ nguyên toàn bộ cổng nghiệm thu còn mở.
- [ ] Cập nhật báo cáo 6 chương, xuất lại `openapi.json`, quay video demo 8–12 phút (gồm kịch bản node failover sống của DVWR), định dạng Word theo mẫu trường và chốt số liệu sau khi đóng `DVWR-P1..P10` và Phase 10–11.