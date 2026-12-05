# Phase 11 — chuẩn bị VPS và vận hành

Ngày đối chiếu: 03/12/2026. Chưa có VPS, DNS hoặc SSH để diễn tập deployment. Phase 09 còn hai lần vượt gate độ trễ của campaign 5.000 join; Phase 10 chưa có provider key/response thật. Đợt này chỉ củng cố đường backup/restore và kiểm tra offline. Không đánh dấu HTTPS, RTO/RPO, rollback hay alert delivery là đã nghiệm thu.

## Kiểm tra backup trước restore

`deploy/scripts/verify-backup.py` đọc backup set mà không giải nén vào host. Nó yêu cầu đúng hai PostgreSQL custom dumps và `keys.tar.gz`, xác minh SHA-256 trong `SHA256SUMS`, chặn entry path traversal, symlink, duplicate, file quá lớn và key sai định dạng. QR signing key phải là file `.key` dài 32 byte; Assistant Data Protection key phải là XML hợp lệ. Hai thư mục key phải có trong archive, nhưng được phép rỗng ở lần deploy đầu trước khi phát vé hoặc tạo conversation. Báo cáo chỉ ghi kích thước, hash và số file, không ghi key material.

`backup.sh` gọi verifier **trước** khi tạo `completed-at.txt`; backup lỗi không trở thành backup hoàn tất. `restore-drill.sh` gọi verifier và yêu cầu completion marker **trước** khi tạo DB tạm, rồi ghi `keyArchiveVerified=true` trong `restore-drill.json`. Lệnh kiểm tra một backup hiện có:

```bash
python3 deploy/scripts/verify-backup.py --backup /opt/tixflow/backend/backups/<backup-id> --require-complete
```

Verifier chứng minh byte và cấu trúc archive tại thời điểm kiểm tra. Restore drill hiện vẫn chỉ phục hồi hai DB sang tên tạm; nó **chưa** phục hồi key volumes vào stack cách ly, kiểm tra login, vé/QR cũ, Redis/RabbitMQ state hoặc đo RTO toàn hệ thống. Backup off-host, retention và quyền truy cập vẫn cần operator xác nhận.

## Bằng chứng local và cổng VPS

Python 3.12 container chạy 9/9 offline test của `deploy/tests/test_*.py`; 5 test mới kiểm tra backup hợp lệ, key directories rỗng ở lần deploy đầu, checksum bị đổi, traversal/symlink và QR key sai dù checksum đúng. Hai Bash script sửa đổi qua `bash -n` trên Linux. Các test dùng dữ liệu và tar archive dùng một lần; không dùng production volume/secret.

Khi có VPS, theo [runbook deployment](phase-12-deployment.md): chốt image digest và domain, cấu hình secret ngoài Git, verify DNS/TLS, deploy có maintenance/backup/migration/smoke, gửi thử alert tới người trực, chuyển backup off-host và thực hiện restore **toàn stack cách ly** với key volumes. Sau đó đo RTO/RPO thực tế, chạy browser purchase/login/QR và rollback image tương thích. Không chuyển production policy từ kết quả offline này.
