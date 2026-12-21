# Báo cáo Minh chứng Nghiệm thu Trình duyệt Thật có Đăng nhập (Authenticated Browser E2E — 21/12/2026)

- **Ngày thực hiện:** 21/12/2026
- **Môi trường:** Stack cách ly `tixflow-acceptance` (`docker-compose.yml` + `docker-compose.dvwr.local.yml`: PostgreSQL 16 `tixflow_acceptance`, Keycloak 26.7.4 `http://localhost:8180`, 3 nút DVWR `dvwr-node-1..3` cổng `8091–8093`, `TixFlow.Api` chế độ `DistributedQpid` cổng `8080`, RabbitMQ + `TixFlow.Worker`, Redis) + `tixflow-frontend` Next.js 16.4.6 standalone (`http://localhost:3000`).
- **Bộ script tái lập:** `tixflow-frontend/scripts/e2e-authenticated-browser.mjs` (Puppeteer + Chrome headless thật, tự đọc `credentials.json` local ngoài Git, không in mật khẩu/JWT ra log).
- **Sự kiện kiểm thử trực tiếp:** `DVWR Browser E2E Concert 20261221125611` (`slug: dvwr-browser-e2e-20261221125611`, `eventSessionId: 505dbb53-0f6a-4c68-b53a-2d82728bff1c`, gồm `GA Standard` 250.000 VND + `VIP Reserved` 500.000 VND ghế `A-1..A-4`, DVWR `Active`, cửa check-in mở trực tiếp).

---

## 1. Các bản sửa lỗi phát hiện & kiểm chứng trực tiếp qua E2E

| Commit (`tixflow-frontend`) | Vấn đề thực tế phát hiện | Giải pháp đã áp dụng & xác minh |
|---|---|---|
| `895fe7e` | Khi tải mới trang HTTP 404 (hoặc trang công khai khi chưa đăng nhập), `keycloak.init({ onLoad: "check-sso" })` không có `silentCheckSsoRedirectUri` nên thực hiện chuyển hướng toàn cửa sổ sang Keycloak → `/auth/callback`. | Cấu hình `silentCheckSsoRedirectUri: config.redirectUri` + `silentCheckSsoFallback: false` và bổ sung bắt `window.self !== window.top` trên `/auth/callback` gửi `postMessage` về parent. Xác minh trên cả built-in browser (`visited_origins: http://localhost:3000`) và Puppeteer desktop/mobile: URL giữ nguyên `/events/does-not-exist-acceptance`, **0 redirect**. |
| `1b8365b` | Sau khi hoàn tất đơn hàng trên một suất diễn có DVWR `Active`, `sessionStorage` vẫn giữ signed Ticket đã dùng (`Pass` đã tiêu thụ), khiến lần mua thứ 2 trên cùng suất diễn chạm `ADMISSION_INTENT_CONFLICT` ở lần bấm đầu trước khi tự retry. | Bổ sung `waitingRoom.clearSession()` trong `lib/waiting-room.ts` và gọi ngay khi thanh toán thành công trong `use-checkout-session.ts`. Xác minh lượt mua thứ 2 (ghế VIP `A-2`) đi mượt qua DVWR và chạm thẳng `MOCK_DECLINED` khi chọn thanh toán từ chối. |
| `932d9b9` | (1) Ở `/organizer/waiting-room`, gọi `loadSessionWaitingRoom()` ngay sau khi lưu đã xóa mất banner xanh xác nhận thành công; (2) `useAdminDashboard()` gọi 6 API `/management/*` (trả 403) khi `Customer` truy cập `/admin` trước khi `ProtectedRoute` chặn UI. | (1) Thêm cờ `preserveFeedback` giữ nguyên toast xanh sau khi lưu & tải lại; (2) Bổ sung guard `isAdmin = auth.ready && auth.authenticated && auth.roles.includes("Admin")` trong `use-admin-dashboard.ts` — loại bỏ hoàn toàn **6/6 lỗi HTTP 403 thừa** trên console. |

---

## 2. Kết quả 9/9 Kịch bản Trình duyệt Thật (`manifest.json` — 21/12/2026)

- **Tổng hợp:** **9/9 PASS**, **0 FAIL**, **0 `pageErrors`**. (7 thông điệp console duy nhất đều là mã HTTP chủ đích của test âm: 5× `404` khi thử URL không tồn tại, 1× `409` khi kiểm thử chặn quét check-in lặp, 1× `404` non-blocking; **0 lỗi 403/500**).

| Mã ca | Mô tả kịch bản thực thi trên trình duyệt thật | Kết quả thực đo | Trạng thái |
|---|---|---|---|
| **FE-01-404** | Tải `/events/does-not-exist-acceptance` trên Desktop (`1280×900`) & Mobile (`390×844`), chờ 3,5s | HTTP `404`, giữ nguyên URL (không redirect `/auth/callback`), `overflowMobile = false`, title `Page not found — TixFlow` | **PASS** |
| **AUTH-05-10** | Customer A đăng nhập Keycloak OIDC PKCE `S256` → tải lại trang (`F5`) → truy cập `/organizer` & `/admin` | `keycloakPkceS256 = true`, về `/account`, giữ nguyên phiên sau `F5` (`stillLoggedIn = true`), chặn UI trên `/organizer` (`404 notFoundWhenDenied`) và `/admin` (`Access denied`, **0 request 403**) | **PASS** |
| **APP-07-16-GA-DVWR** | Customer A chọn `GA Standard` (`Z1`) → vào hàng chờ DVWR (`Nút #1`, vị trí & ETA động) → Hold → Checkout → Mock `Succeeded` → `/account/tickets` → mở modal `View e-Ticket` | Vượt cổng DVWR thành công, tạo vé thật `TF-1107C7069B8A4FFA97F91421F38D77CA`, ảnh QR `data:image/png;base64,...` hiển thị sắc nét (`hasQrPng = true`) | **PASS** |
| **APP-13-18-RESERVED** | Customer A chọn `VIP Reserved` (`Z2`, ghế backend `A-2`) → thử thanh toán `Failed` → hiện lỗi `MOCK_DECLINED` → đổi sang `Succeeded` thử lại cùng Hold/Order | Hiển thị rõ lỗi `MOCK_DECLINED`, thử lại thành công sang `/checkout/success` và xuất vé `VIP Reserved` ghế `A-2` trên `/account/tickets` | **PASS** |
| **AUTH-11-14-SWITCH** | Customer A bấm `Log Out` (Keycloak end-session) → Customer B đăng nhập OIDC PKCE `S256` → mở `/account/tickets` | Cách ly hoàn toàn tài khoản (`leakedNewEvent = false`), không rò rỉ vé/đơn của Customer A | **PASS** |
| **ORG-DVWR-PANEL** | Organizer A đăng nhập → mở `/organizer/waiting-room` → chọn suất diễn → đổi `maxConcurrentAdmissions` + audit reason → lưu → `F5` reload | Hiện banner xanh `Đã lưu chính sách phòng chờ (Active, version 3) và đồng bộ tới cụm DVWR.`; sau reload giữ nguyên `Active · v3` và `maxConcurrentAdmissions = 20`; thẻ AI hiển thị live `Low · Shadow`, `baseline-trend-v1`, `HEALTH_OK` | **PASS** |
| **APP-21-24-CHECKIN** | Organizer A mở `/organizer/attendees` → nhập mã vé `TF-1107C7069B8A4FFA97F91421F38D77CA` → check-in lần 1 → quét lặp lần 2 → `F5` reload | Lần 1: `Check-in thành công ... (Asia/Ho_Chi_Minh)`; Lần 2: bị từ chối `TICKET_ALREADY_USED` (HTTP `409`); sau reload bảng giữ nguyên trạng thái `Used` / `Đã check-in` | **PASS** |
| **ORG-ORDERS-ANALYTICS** | Organizer A mở `/organizer/orders` và `/organizer/analytics` | Hiển thị khớp đơn hàng & doanh thu thực từ PostgreSQL | **PASS** |
| **APP-25-27-ADMIN** | Admin đăng nhập OIDC PKCE `S256` → mở `/admin` (Tổng quan toàn sàn & tab `Tài khoản (Users)`) | Hiển thị tổng quan toàn sàn (`8 Organizers`, `115` sự kiện, `2.300.000 ₫`, `2/8` vé check-in) và bảng tài khoản thật từ DB | **PASS** |

---

## 3. Kiểm chứng Bất biến CSDL PostgreSQL sau E2E (`database/load/verify.sql`)

Chạy trực tiếp trên `tixflow_acceptance` ngay sau khi hoàn tất toàn bộ 9 kịch bản trình duyệt:

```json
{
  "oversold": 0,
  "inventory_mismatch": 0,
  "duplicate_active_seats": 0,
  "seat_inventory_mismatch": 0,
  "duplicate_holds": 0,
  "duplicate_orders": 0,
  "duplicate_payments": 0,
  "duplicate_provider_references": 0,
  "duplicate_tickets": 0,
  "missing_paid_tickets": 0,
  "overdue_holds": 0,
  "paid_orders": 10,
  "tickets": 10
}
```

Toàn bộ **11/11 bất biến giao dịch & tồn kho = 0 vi phạm (`oversold = 0`)**.

---

## 4. Truy vết Ảnh chụp Minh chứng (SHA-256 — `artifacts/acceptance/browser-e2e-20261221/`)

| File ảnh minh chứng | SHA-256 |
|---|---|
| `01-404-desktop.png` | `CB0DD000E799E521874DC9E223A2B05C4A8708819A604019C5A6B001D3AA95DA` |
| `01-404-mobile.png` | `FBFE2EFC7D024AA81B4B00243AAB8AA202ACE42CA6CE43A32BA91F46B77F2645` |
| `02-customerA-account.png` | `A0181090FC3EBDF7A6D0A0954078DA8AF3C608DC82183FE4A3161CC53986D3A4` |
| `03-customerA-checkout-dvwr.png` | `6BB7C31582898212F946B7C055EA703C4E2A716C593F2CBD78D428F810B885C0` |
| `03-customerA-qr-modal.png` | `E5DF3822285501865EDCC2CCDD42AB23DB68A3E2FBB4104EAF5423EF6B474770` |
| `04-customerA-payment-declined.png` | `E3F411A6C7331C13798D9256A5266B86C9BE732CFF77884C2D6B53F35022F10B` |
| `04-customerA-reserved-ticket.png` | `69BA1C24B0EF097A738E7D8D8D54BD4AFC999A950B13B025EF9649B2913C82A0` |
| `05-customerB-isolation.png` | `82411C2C65EE00B1ED0DC023D69D7FB47105AD57A407BDEEC65E67F4B485EE18` |
| `06-organizer-waiting-room-saved.png` | `B7C0EC1E2551A9C63C4C6B6292960B5FB11BE27452806E6D7F2825FF3E8F646E` |
| `06-organizer-checkin-duplicate-409.png` | `BBA1E8FEFD5FCBD58BEB6D484F3E29CA93494F7E6F23EB3A007EF5AE11BED43A` |
| `07-admin-overview.png` | `4E9AE273E917A4E473D8E7DC0854CC36B4D925E57CF3596189AF8B54D00978BC` |
