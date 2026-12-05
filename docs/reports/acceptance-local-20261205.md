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
