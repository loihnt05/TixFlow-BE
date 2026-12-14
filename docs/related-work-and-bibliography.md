# Tổng quan Nghiên cứu Học thuật, Đối chiếu Giải pháp Virtual Waiting Room và Tài liệu Tham khảo

- **Ngày biên soạn:** 14/12/2026
- **Mục đích:** Hoàn thiện phần **Tổng quan nghiên cứu (Related Work)**, **Bảng so sánh kiến trúc đa chiều** và **Danh mục Tài liệu Tham khảo học thuật chuẩn** cho báo cáo Khóa luận Tốt nghiệp TixFlow (đáp ứng yêu cầu còn thiếu tại Gate `G7` của [release-checklist.md](release/release-checklist.md) và [thesis-report.md](release/thesis-report.md)).
- **Nguồn nền tảng đối chiếu:** Luận văn *Distributed Virtual Waiting Room* (Josja Koopmans, Đại học Radboud, 28/07/2024) [1] cùng hệ thống công trình về hàng đợi ưu tiên phân tán, kiểm thử mô phỏng xác định và phòng chờ ảo thương mại [2]–[12].

---

## 1. Bối cảnh Học thuật và Thực tiễn của Virtual Waiting Room

Như Koopmans (2024) [1] chỉ ra, dù **Virtual Waiting Room (phòng chờ ảo)** được sử dụng rộng rãi trong thực tế (mở bán vé hòa nhạc, phân bổ lịch tiêm chủng, flash sale thương mại điện tử), tài liệu học thuật công khai về đặc tả và kiến trúc phòng chờ ảo phân tán còn rất hạn chế. Phần lớn giải pháp hiện hữu đến từ các nhà cung cấp hạ tầng đám mây thương mại (Cloudflare, AWS, Queue-it) vốn thường đóng mã nguồn hoặc ẩn giấu chi tiết thuật toán điều phối, và nhìn chung **ưu tiên thông lượng (*throughput*) hơn là tính công bằng FIFO nghiêm ngặt (*fairness*)**.

Ngược lại, bài toán đặt vé sự kiện của **TixFlow** có đặc thù kép:
1. Cần **điều tiết lưu lượng đột biến công bằng** tại cửa ngõ để bảo vệ hệ thống lõi khỏi bão truy cập (*thundering herd*);
2. Phải đảm bảo **tính bất biến giao dịch tồn kho cứng (`oversold = 0`)** cho cả vé số lượng (*General Admission*) lẫn vé ghế cố định (*Reserved Seating*), kết hợp xử lý retry (*idempotency*), thanh toán bất đồng bộ và đối soát vé QR.

Phần dưới đây phân tích các nhóm giải pháp tiêu biểu trong công nghiệp và học thuật, từ đó làm rõ vị trí kiến trúc và sự đánh đổi (*trade-offs*) của TixFlow.