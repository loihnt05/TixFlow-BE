# Nghiệm thu API local trên stack cách ly — 05/12/2026

Đây là kết quả trên Docker Compose project `tixflow-acceptance`, database `tixflow_acceptance`, API/Worker build từ nhánh `dev` tại commit `a2b9b56`. Không phải browser E2E hoặc nghiệm thu VPS. Stack ban đầu đã có 102 event nhưng không có Hold/Order; không xóa volume hay reset dữ liệu. Khi khởi động phải đặt `POSTGRES_DB=tixflow_acceptance` cho Compose để API và migration cùng trỏ đúng DB. Lần đầu để mặc định `tixflow` khiến migration dừng trước khi API chạy; khởi động lại với tên DB đúng thì toàn bộ service healthy, API `/health` trả 200 và Keycloak discovery đúng realm.

## Fixture và tài khoản

- Refresh hai fixture booking với anchor `2026-12-05T00:00:00Z`: 2 event, 2 session, 2 ticket type, 2 inventory, 2 seat và 5 invariant đều đạt. Chạy lại cùng anchor cho `INSERT 0`, `UPDATE 0`; anchor khác bị từ chối. SQL cũng từ chối chạy trên database `postgres`.
- Realm Keycloak cũ chưa có client `tixflow-dev-login`. `Provision-AcceptanceAccounts.ps1` đồng bộ client và ba role scope từ realm JSON, rồi tạo/xác minh 2 Customer, 2 Organizer, 1 Admin. Mật khẩu ngẫu nhiên chỉ nằm trong `artifacts/acceptance/private-accounts-20261205T070116122Z/credentials.json` (Git ignored); token chỉ ở bộ nhớ tiến trình.
- `Test-AcceptanceAccounts.ps1` xác minh 5 profile riêng biệt với đúng một application role mỗi người. `Test-AcceptanceAuthAccess.ps1` đạt 10/10 trường hợp 401/403. Hai manifest không chứa JWT/password.

## Bốn kịch bản booking API

| Kịch bản | Run ID | Actual |
| --- | --- | --- |
| Cancel | `ec656c4a-61a8-4268-ab01-1724f7035165` | PASS; hủy/replay, tồn kho GA trở về `held=0`, `sold=0` |
| Purchase | `c7f2ba2a-998c-4989-962f-c63f04575d4b` | PASS; Hold/checkout/payment replay, 1 Order Paid, 1 Ticket, Customer B không đọc được vé/QR của A; kho fixture một vé `held=0`, `sold=1` |
| Failed | `e2e2c356-6bd3-47ca-bab9-7fe17ff2a0d6` | PASS; Payment Failed, Order PendingPayment, không phát Ticket |
| Timeout | `6b343b1b-28b1-440b-8467-f032da2407d2` | PASS; Payment Failed, Order PendingPayment, không phát Ticket |

Cancel/Purchase dùng GA fixture event `a1200000-0000-4000-8000-000000000001`, session `a1210000-0000-4000-8000-000000000001`, ticket type `a1220000-0000-4000-8000-000000000001` có 1 vé. Failed/Timeout dùng event `30000000-0000-0000-0000-000000000009`, session `40000000-0000-0000-0000-000000000009`, ticket type `50000000-0000-0000-0000-000000000010` có đủ sức chứa. Sau hai ca lỗi, hai Hold tạm giữ vé; truy vấn DB sau thời điểm hết hạn xác nhận cả hai là `Expired` và inventory của ticket type này trở về `held_quantity=0` (tổng 3.000, đã bán 642). Đây là quan sát Worker giải phóng vé trong lượt local, chưa thay cho ca race/restart/expiry có kiểm soát. Runner lưu ID/route/HTTP status, không lưu token, password hay QR. Sáu file evidence tài khoản/API được kiểm tra không chứa giá trị mật khẩu hoặc trường token.

## Chạy lại trên stack nghiệm thu mới

Đứng tại backend root, dùng project cách ly và DB fixture tường minh. `Provision-AcceptanceAccounts.ps1` tạo credentials trong `artifacts/acceptance/private-accounts-*/credentials.json`; nếu lượt tạo user bị ngắt, truyền chính file đó qua `-CredentialsPath` để tiếp tục thay vì tạo mật khẩu khác.

```powershell
$previousDb = $env:POSTGRES_DB
try {
    $env:POSTGRES_DB = 'tixflow_acceptance'
    docker compose -p tixflow-acceptance up -d --build --wait
} finally { $env:POSTGRES_DB = $previousDb }

$previousProject = $env:COMPOSE_PROJECT_NAME
try {
    $env:COMPOSE_PROJECT_NAME = 'tixflow-acceptance'
    ./scripts/Invoke-DemoAcceptanceRefresh.ps1 -AnchorUtc '2026-12-05T00:00:00Z'
} finally { $env:COMPOSE_PROJECT_NAME = $previousProject }

./scripts/Provision-AcceptanceAccounts.ps1
./scripts/Run-BookingAcceptanceLocal.ps1 -Scenario cancel `
    -CredentialsPath 'artifacts/acceptance/private-accounts-<timestamp>/credentials.json' `
    -EventId a1200000-0000-4000-8000-000000000001 `
    -SessionId a1210000-0000-4000-8000-000000000001 `
    -TicketTypeId a1220000-0000-4000-8000-000000000001
```

Ví dụ trên chỉ dành cho project nghiệm thu mới. Dùng fixture có đủ vé hoặc DB mới cho các lượt Purchase tiếp theo; runner không tự xóa giao dịch.

## Evidence local

| Artifact trong `artifacts/acceptance/` | SHA-256 |
| --- | --- |
| `seed-20261205T065227582Z/manifest.json` | `3374a2965a1355dc936d73fe9e14a9d3df9074f55eb70b479f14a793f1cf171e` |
| `seed-20261205T065307254Z/manifest.json` | `025a8fbe34a2574881b9178cd9787ce06b9f357d18687dc97c49b1caba532c1b` |
| `accounts-20261205T071116437Z/manifest.json` | `1792819d32d49cbbcf7f0d877a5e2a2882c2204c7181f2088eb3f69a381e3006` |
| `auth-access-20261205T071116697Z/manifest.json` | `c5cd74a62794d602548c860f370cbdc24ecd149d57d8a730376d5120344f7c04` |
| `booking-ec656c4a-61a8-4268-ab01-1724f7035165/report.json` | `7daeedcaf8884c6ad6a6672a42950b50234b52d2b809619d5d122b29ac617eee` |
| `booking-c7f2ba2a-998c-4989-962f-c63f04575d4b/report.json` | `76d96dd1780b533c7700e3a87de5838a607b948f800245d15a566ac50c9c441c` |
| `booking-e2e2c356-6bd3-47ca-bab9-7fe17ff2a0d6/report.json` | `67fa3a6cc1a5d6b35625ea7700d03715652c0d959b19a7b2acd98e89b1177407` |
| `booking-6b343b1b-28b1-440b-8467-f032da2407d2/report.json` | `f74972526540776f51a37f8f38d784b8dcbe18cebbb24056034b9cd92fe9b4e6` |
| `hold-expiry-20261205/report.json` | `3501e0a77a1b2b910e135331f01ab99fa06c72f58883bb4b42e7749aa2096e67` |

Các cổng còn mở: thử refresh lần đầu trên DB mới đã có Hold, ownership giữa hai Organizer/Customer, login/refresh/logout và checkout trên browser, reserved seating, check-in trong cửa sự kiện, tranh vé, expiry/restart, invariant DB sau tải. Fixture check-in hiện bắt đầu ngày 06/01/2027 nên không dùng `--checkin` trong các run này. Cần môi trường sạch hoặc fixture mới trước khi lặp lại ca Purchase một vé.
