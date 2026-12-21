# Báo cáo Nghiệm thu Hệ thống, Quan sát Vận hành & Hồ sơ Bàn giao (`DVWR-P10` — Local Engineering Gate)

- **Ngày thực hiện:** 20/12/2026
- **Phạm vi:** Đóng toàn bộ các đầu việc kỹ thuật, quan sát vận hành (Observability / Production Compose / CI), nghiệm thu E2E full-stack (API + 3 nút DVWR + Keycloak + Worker + PostgreSQL + Trình duyệt thật), xuất lại `openapi.json` (62 endpoints) và đồng bộ bộ hồ sơ Khóa luận Tốt nghiệp (`docs/release/`).
- **Minh bạch ranh giới ngoài hạ tầng local:** Ba hạng mục phụ thuộc tài nguyên/dịch vụ ngoài không thể tự đóng từ máy local được giữ nguyên trạng thái mở tường minh ở Mục 6: (1) chấm điểm 20 ca AI Booking Assistant với `OPENAI_API_KEY` thật, (2) triển khai VPS thật có tên miền/HTTPS và diễn tập Restore đo RTO/RPO thật, và (3) quay video thuyết minh thao tác thực tế dài 8–12 phút.

---

## 1. Nâng cấp Quan sát Vận hành & Đóng gói Production cho Cụm DVWR (`DVWR-P10A`)

### Các thay đổi triển khai & kiểm chứng
1. **Prometheus `/internal/metrics` trên từng nút `TixFlow.WaitingRoom.Node`:**
   - Bổ sung [NodeMetricsEndpoints.cs](../../src/TixFlow.WaitingRoom.Node/Endpoints/NodeMetricsEndpoints.cs) xuất 19 chuỗi metric chuẩn Prometheus (`text/plain; version=0.0.4; charset=utf-8`) không phát sinh phụ thuộc NuGet mới: `tixflow_dvwr_node_known_peers`, `tixflow_dvwr_node_active_sessions`, `tixflow_dvwr_node_is_root`, `tixflow_dvwr_node_waiting_for_parent`, `tixflow_dvwr_node_tree_iteration`, `tixflow_dvwr_node_tree_members`, `tixflow_dvwr_node_tree_neighbors`, `tixflow_dvwr_node_conflict_rebuilds_total`, `tixflow_dvwr_node_local_waiting_tickets`, `tixflow_dvwr_node_local_evicted_tickets`, `tixflow_dvwr_node_active_passes`, `tixflow_dvwr_node_desired_user_count`, `tixflow_dvwr_node_fast_path_slots_available`, `tixflow_dvwr_node_fast_path_slot_budget`, `tixflow_dvwr_node_refresh_interval_ms`, `tixflow_dvwr_node_traffic_regime` (`0=Low`, `1=Normal`, `2=HighSurge`), `tixflow_dvwr_node_eviction_rate_per_second`, `tixflow_dvwr_node_global_waiting_estimate`, `tixflow_dvwr_node_global_active_estimate`.
   - Bổ sung test tích hợp 3 nút Kestrel sống `LiveThreeNodeCluster_InternalMetricsEndpointExposesPrometheusQpidSwimTagSeries` trong `DvwrLiveThreeNodeClusterTests.cs`.
2. **Production Docker Compose, CI & Secret Validation:**
   - Cập nhật [docker-compose.production.yml](../../docker-compose.production.yml) bổ sung cụm 3 nút DVWR (`dvwr-node-1..3`, mỗi nút `0.5 vCPU / 256 MiB`, Workstation GC, mạng nội bộ `data`), nối `TixFlow.Api` với `WaitingRoom__Engine=DistributedQpid`, `WaitingRoom__Distributed__Nodes__1..3`, khóa ký/bí mật cụm và mount mô hình dự báo AI.
   - Cập nhật [.env.production.example](../../.env.production.example), [prepare.py](../../deploy/scripts/prepare.py), [test_prepare.py](../../deploy/tests/test_prepare.py) (bắt buộc digest `@sha256:` cho `WAITING_ROOM_NODE_IMAGE` và secret độc lập 32–128 ký tự cho `DVWR_CLUSTER_SECRET`, `DVWR_SIGNING_KEY`), [integration.py](../../deploy/tests/integration.py) (đếm động toàn bộ 18 migration thay vì cứng 11), [deploy.sh](../../deploy/scripts/deploy.sh), [smoke.sh](../../deploy/scripts/smoke.sh) và CI [.github/workflows/production.yml](../../.github/workflows/production.yml) (build thêm image `tixflow-waiting-room-node`).
   - Bổ sung [docker-compose.dvwr.local.yml](../../docker-compose.dvwr.local.yml) phục vụ dựng nhanh stack local + 3 nút DVWR.
   - Khắc phục lỗi idempotency thực tế trong [016_waiting_room_admission_capacity.sql](../../database/migrations/016_waiting_room_admission_capacity.sql) (bọc `ADD CONSTRAINT ck_waiting_room_admission_capacity` trong khối `DO $$ IF NOT EXISTS ...`) và tương thích Windows PowerShell 5.1/7 cho [Test-AcceptanceAuthAccess.ps1](../../scripts/Test-AcceptanceAuthAccess.ps1) và [Test-AcceptanceOwnership.ps1](../../scripts/Test-AcceptanceOwnership.ps1).
3. **Prometheus Scrape, 17 Alert Rules & Grafana Dashboard (14 Panels):**
   - Cập nhật [prometheus.yml](../../deploy/monitoring/prometheus.yml) scrape thêm job `dvwr-node` (`dvwr-node-1..3:8080/internal/metrics`).
   - Cập nhật [alerts.yml](../../deploy/monitoring/alerts.yml) bổ sung 6 luật cảnh báo DVWR (`DvwrNodeDown`, `DvwrClusterMajorityLost`, `DvwrClusterNoQpidRoot`, `DvwrClusterMultipleQpidRoots`, `DvwrAiHighSurge`, `DvwrAiFallbackTriggered`), tổng **17 rules**.
   - Cập nhật [dashboard.json](../../deploy/monitoring/dashboard.json) bổ sung **6 panel DVWR chuyên dụng** (tổng **14 panels**): nút sống & SWIM peers, QPID Root & tree iteration, hàng chờ & active passes, tốc độ xả TAG & fast-path slots, AI desired vs recommended target, và AI traffic regime & fallbacks.

### Kết quả kiểm chứng tự động (`DVWR-P10A`)
| Bộ kiểm chứng | Lệnh thực thi | Kết quả |
|---|---|---|
| Release Build toàn solution (10/10 project) | `dotnet build TixFlow.sln -c Release` | **PASS (0 Warning, 0 Error)** |
| Bộ test DVWR Core + Live HTTP Cluster + Hold Gate | `dotnet test tests/TixFlow.Api.Tests -c Release --filter "FullyQualifiedName~Dvwr"` | **70/70 Passed, 0 Failed** |
| Bộ test Deterministic Simulation (1 ms tick, đến 10.000 user) | `dotnet test tests/TixFlow.WaitingRoom.SimTests -c Release` | **51/51 Passed, 0 Failed** |
| Deployment config & Backup verifier unit tests | `python3 -m unittest discover -s deploy/tests -v` | **9/9 Passed** |
| Production Compose validation | `docker compose -f docker-compose.production.yml config --quiet` | **VALID** |
| Prometheus config & alerting rules | `promtool check config` & `promtool check rules` (`prom/prometheus:v3.7.3`) | **VALID (17/17 rules)** |
| Grafana dashboard JSON | Parse `deploy/monitoring/dashboard.json` | **VALID (14 panels)** |

---

## 2. Nghiệm thu Full-Stack trên Stack Cách ly `tixflow-acceptance` + 3 Nút DVWR (`DVWR-P10B`)

Chạy trực tiếp trên 10 container sống (`postgres`, `keycloak-postgres`, `keycloak`, `redis`, `rabbitmq`, `dvwr-node-1..3`, `api` chế độ `DistributedQpid`, `worker`) trên cơ sở dữ liệu `tixflow_acceptance`:

| Hạng mục nghiệm thu | Phạm vi kiểm tra thực tế | Kết quả |
|---|---|---|
| **3 Nút DVWR `/health` & `/internal/metrics`** | Cả 3 cổng `8091`, `8092`, `8093` báo `knownPeers=3` và xuất đúng Prometheus text format (`tixflow_dvwr_node_*`) | **PASS (3/3)** |
| **5 Tài khoản Keycloak (`Test-AcceptanceAccounts.ps1`)** | Xác minh `Customer A/B`, `Organizer A/B`, `Admin` độc lập `sub`/`email`/`id`/role duy nhất trên `/api/v1/users/me` | **PASS (5/5)** |
| **Phân quyền 401/403 (`Test-AcceptanceAuthAccess.ps1`)** | Guest, invalid JWT, Customer gọi route Organizer/Admin, Organizer gọi route Customer/Admin | **PASS (10/10)** |
| **Ma trận Ownership đầy đủ 8 ID (`Test-AcceptanceOwnership.ps1`)** | 2 Event (`Organizer A/B`), 2 Order (`Customer A/B`), 2 Hold (`Customer A/B`), 2 Ticket + QR (`Customer A/B`), kèm quyền Admin | **PASS (28/28 checks)** |
| **Luồng DVWR End-to-End (Event A)** | Vượt cổng Hold không có Pass bị chặn (**HTTP 409**) → Customer A `Join` DVWR (`nodeId=1`) → nhận Pass → `Hold` → `Checkout` → Mock Payment `Succeeded` → Worker phát vé QR thật (`data:image/png`) | **PASS** |
| **Vé ghế cố định & Chống đặt trùng (Event B)** | Customer B giữ ghế Reserved thành công; Customer A cố giữ đúng ghế đó bị từ chối **HTTP 409 Conflict**; Customer B thanh toán và nhận vé QR thật | **PASS** |
| **Check-in QR thật & Báo cáo quản trị** | Organizer B check-in vé của Event A bị chặn (**HTTP 404**); Organizer A check-in trong khung giờ mở cửa thành công (**HTTP 200 `Used`**); quét lặp cùng vé với `Idempotency-Key` mới bị chặn (**HTTP 409 `TICKET_ALREADY_USED`**); đọc `/management/orders`, `/attendees`, `/analytics` & `/management/users` khớp DB | **PASS** |
| **Live Docker `docker kill` Failover trên DVWR** | Siết `maxConcurrentAdmissions=1`; Customer B xếp hàng trên `dvwr-node-1`; giết sống container `tixflow-acceptance-dvwr-node-1-1`; Customer B gọi `GET /waiting-room/status` kèm `X-Waiting-Room-Ticket` tự động chuyển sang **`dvwr-node-2`** (`status=Waiting`, **`requeuedOnFailover=true`**) giữ nguyên thứ tự chờ; khởi động lại `dvwr-node-1` cụm hồi phục 3/3 | **PASS** |
| **Kiểm chứng bất biến CSDL (`database/load/verify.sql`)** | Kiểm tra toàn bộ 11 bất biến tồn kho, ghế, đơn hàng, thanh toán, vé trên `tixflow_acceptance` | **PASS (`oversold = 0`, 0 vi phạm)** |
| **AI Assistant Status & Preflight 20 case** | `/api/v1/assistant/status` trả `{"status":"fallback","provider":"OpenAI","model":"gpt-5.4-mini","confirmationRequired":true}`; `Prepare-Phase10Cases.py` sinh 20 case và `Evaluate-Phase11.py --preflight-only` phát hiện chính xác fixture 1 vé `LASTGA` đã bán hết ở lượt 05/12 (chứng minh cơ chế chặn preflight trước khi tốn quota AI) | **PASS (Preflight verified; chờ `OPENAI_API_KEY`)** |

---

## 3. Nghiệm thu Trình duyệt Thật (`http://localhost:3000` + Keycloak `http://localhost:8180`)

Chạy trên bản Next.js 16.4.6 standalone production (`http://localhost:3000`) kết nối trực tiếp API thật (`http://localhost:8080`) và Keycloak (`http://localhost:8180`):

| Kịch bản Trình duyệt | Kết quả quan sát thực tế | Trạng thái |
|---|---|---|
| **1. Trang chủ (`/`)** | HTTP `200`, đầy đủ CSS/JS/font (đã bổ sung hook `postbuild` `scripts/copy-standalone-assets.mjs` tự đồng bộ `.next/static` & `public` vào `.next/standalone/` và bổ sung fallback `getHomeEvents()` trong `lib/mock-api/events.ts` để hiển thị sự kiện thật ngay cả trên DB không có poster CDN Zipevent), 0 lỗi console, thanh điều hướng hiển thị `Log in` / `Sign up`. *(Lưu ý: thẻ sự kiện trên trang chủ dùng route ngắn `/e/[slug]`.)* | **PASS** |
| **2. Khám phá & Lọc sự kiện (`/events`)** | HTTP `200`, tải 12 thẻ sự kiện thật từ API; tìm `"Summit"` lọc còn đúng 3 sự kiện; lọc `"Online"` còn đúng 5 sự kiện, 0 lỗi console. | **PASS** |
| **3. Xử lý 404 thật (`/events/does-not-exist-acceptance`)** | HTTP `404 Not Found`, title `"Page not found — TixFlow"`, hiển thị màn hình `Error 404 · Page not found` kèm nút `"Back to home"` / `"Discover events"`. *(Ghi nhận trung thực: một nhịp sau render 404, auth client kích hoạt redirect nền tới `/auth/callback` — đã ghi nhận làm mục cần tinh chỉnh ở FE auth provider.)* | **PASS (với ghi chú)** |
| **4. Trang chi tiết sự kiện DVWR Desktop (`1280×800`) & Mobile (`390×844`)** | URL `/events/dvwr-p10-concert-a-20261220143101` trả HTTP `200`, hiển thị đúng tiêu đề, lịch diễn `(UTC+7)`, địa điểm, hạng vé `GA Standard` `250,000 VND`; trên mobile `390×844` chiều rộng body `382,4 px` không tràn ngang; bấm `+` cập nhật `Grand Total 250,000 VND` và kích hoạt link `/checkout?...`. | **PASS** |
| **5. Trang Trợ lý AI (`/assistant`)** | HTTP `200`, 0 lỗi console, hiển thị `"Trợ lý đặt vé"`, nhãn `"Customer Protected"` và cổng yêu cầu đăng nhập khách hàng sạch sẽ. | **PASS** |
| **6. Luồng chuyển hướng Keycloak OIDC + PKCE (`S256`)** | Bấm `Log in` → `/login` → `Continue to sign in` chuyển hướng HTTP `200` sang `http://localhost:8180/realms/tixflow/protocol/openid-connect/auth` với `client_id=tixflow-web`, `response_type=code`, `code_challenge_method=S256`. | **PASS** |

---

## 4. Xuất OpenAPI Mới nhất & Đồng bộ Hồ sơ KLTN (`DVWR-P10C`)

- Đã xuất lại [openapi.json](../release/openapi.json) và [openapi-provenance.json](../release/openapi-provenance.json) từ API sống build từ source hiện tại: **62 endpoints** (đầy đủ `/api/v1/waiting-room/join`, `/status`, `/leave`, `/active/{holdId}/heartbeat`, `/management/event-sessions/{sessionId}/waiting-room-policy/ai-control`, `/management/orders`, `/attendees`, `/analytics`, `/tickets/check-ins`, `/assistant/*`, `/auth/login`).
- Đã cập nhật đồng bộ [thesis-report.md](../release/thesis-report.md), [diagrams.md](../release/diagrams.md), [api-guide.md](../release/api-guide.md), [demo-script.md](../release/demo-script.md), [defense-outline.md](../release/defense-outline.md) và [release-checklist.md](../release/release-checklist.md).

---

## 5. Minh chứng SHA-256

| Artifact | SHA-256 |
|---|---|
| `artifacts/acceptance/accounts-20261220T143101003Z/manifest.json` | `A9F9174230EFA6CC2A7A297AEE73B408C15E822851BA7330DF50B8153229ED82` |
| `artifacts/acceptance/auth-access-20261220T143101082Z/manifest.json` | `CA5C127DAA535DD8779ED17839DDA3E4585C26BDE8ADD461C90E422A219F7F27` |
| `artifacts/acceptance/ownership-20261220T143107964Z/manifest.json` | `8ECD3CF795A137A39F679C726A23BDD32853A92FF5AFAE17298C7ED8A5C74EC6` |
| `docs/release/openapi.json` (62 paths) | `986978012B39B3FE2F19B85DB1C16013C23AE27900BA41BA6221FE73E4BF5C90` |
| `docs/release/openapi-provenance.json` | `DCA8DA85C909ADFECF7A4E47C3E2F1D6BD549D0520CEE5A1E036D668D06A02E4` |
| `deploy/monitoring/dashboard.json` (14 panels) | `75433413560A386BD80C7F2D93342BFEC8F60EA66FD97DD6B9075B7551B5AE8A` |
| `docker-compose.production.yml` | `82003FEAE7C79525863C9B512AC2DBED9CDCA94D2516A240C577CDA57335AE1C` |

---

## 6. Ba Cổng Phụ thuộc Ngoài Hạ tầng Local (Chờ Tài nguyên / Thao tác Người dùng)

1. **G2 — Live AI Evaluation:** Cần người dùng cung cấp `OPENAI_API_KEY` (ngoài Git) và chạy `Evaluate-Phase11.py` trên DB sạch có fixture chưa bán hết để chấm 20 case + hội thoại nhiều lượt.
2. **G3 & G4 — Triển khai VPS Thật & Restore Drill:** Cần VPS Linux + DNS 4 tên miền + registry GHCR image digest (`api`, `worker`, `waiting-room-node`, `frontend`) để chạy `deploy.sh`, `smoke.sh` (TLS/HTTPS) và diễn tập `backup.sh` / `restore-drill.sh` đo RTO/RPO thực tế.
3. **G6 & G7 — Video Demo 8–12 phút & Định dạng Word Mẫu trường:** Người thực hiện quay video thao tác trực tiếp trên màn hình (kèm kịch bản kill nóng 1 nút DVWR trong [demo-script.md](../release/demo-script.md)) và đưa [thesis-report.md](../release/thesis-report.md) vào biểu mẫu Word của Khoa CNPM (ĐH CNTT – ĐHQG-HCM).
