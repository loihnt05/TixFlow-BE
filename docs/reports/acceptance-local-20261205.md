# Nghiệm thu API local trên stack cách ly — 05/12/2026

Đây là kết quả trên Docker Compose project `tixflow-acceptance`, database `tixflow_acceptance`, API/Worker build từ nhánh `dev` tại commit `a2b9b56`. Không phải browser E2E hoặc nghiệm thu VPS. Stack ban đầu đã có 102 event nhưng không có Hold/Order; không xóa volume hay reset dữ liệu. Khi khởi động phải đặt `POSTGRES_DB=tixflow_acceptance` cho Compose để API và migration cùng trỏ đúng DB. Lần đầu để mặc định `tixflow` khiến migration dừng trước khi API chạy; khởi động lại với tên DB đúng thì toàn bộ service healthy, API `/health` trả 200 và Keycloak discovery đúng realm.

## Fixture và tài khoản

- Refresh hai fixture booking với anchor `2026-12-05T00:00:00Z`: 2 event, 2 session, 2 ticket type, 2 inventory, 2 seat và 5 invariant đều đạt. Chạy lại cùng anchor cho `INSERT 0`, `UPDATE 0`; anchor khác bị từ chối. SQL cũng từ chối chạy trên database `postgres`.
- Realm Keycloak cũ chưa có client `tixflow-dev-login`. `Provision-AcceptanceAccounts.ps1` đồng bộ client và ba role scope từ realm JSON, rồi tạo/xác minh 2 Customer, 2 Organizer, 1 Admin. Mật khẩu ngẫu nhiên chỉ nằm trong `artifacts/acceptance/private-accounts-20261205T070116122Z/credentials.json` (Git ignored); token chỉ ở bộ nhớ tiến trình.
- `Test-AcceptanceAccounts.ps1` xác minh 5 profile riêng biệt với đúng một application role mỗi người. `Test-AcceptanceAuthAccess.ps1` đạt 10/10 trường hợp 401/403. Hai manifest không chứa JWT/password.
