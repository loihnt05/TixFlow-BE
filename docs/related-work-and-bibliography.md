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
---

## 2. Phân tích Các Hệ thống Virtual Waiting Room Tiêu biểu

### 2.1. Cloudflare Waiting Room (2021–2023)

Cloudflare xây dựng phòng chờ ảo trên nền mạng biên phân tán **Cloudflare Workers và Durable Objects** (Semeria, Thomas, & Jacob, 2021 [10]; Thomas, 2023 [11]):
- **Cơ chế xếp hàng:** Gom tất cả người dùng đến trong cùng một cửa sổ **1 phút** vào chung một nhóm (*1-minute bucket*). Các nút mạng trao đổi tổng số lượng người dùng trong từng bucket thay vì trạng thái từng cá nhân.
- **Cơ chế xả hàng (*eviction*):** Xả toàn bộ các bucket cũ nhất hoặc xả một phần của bucket biên. Với người dùng nằm trong bucket bị xả một phần, việc ai được vào trước mang tính **ngẫu nhiên**.
- **Kích hoạt động (*dynamic activation*):** Chỉ đưa khách vào phòng chờ khi số người truy cập thực tế vượt ngưỡng cấu hình, tránh tạo ma sát khi lưu lượng thấp [11].
- **Ưu điểm:** Khối lượng dữ liệu trao đổi giữa các nút bị chặn trên và dễ dự đoán, mang lại thông lượng gần như không giới hạn ở quy mô toàn cầu.
- **Hạn chế:** Thứ tự ra khỏi hàng chờ thường xuyên lệch khỏi FIFO thực sự (chỉ tạo *"cảm giác công bằng"* ở mức độ phút); phụ thuộc chặt vào hạ tầng độc quyền Cloudflare và tách rời với trạng thái tồn kho chi tiết của ứng dụng phía sau.
### 2.2. AWS Virtual Waiting Room

Amazon AWS cung cấp mẫu kiến trúc mã nguồn mở **Virtual Waiting Room on AWS** [3]:
- **Cơ chế xếp hàng:** Gán cho mỗi người dùng một mã số tự tăng (*incrementing ID*) và lưu hồ sơ vào **Amazon DynamoDB** cùng bộ đếm toàn cục đặt trên **Amazon ElastiCache for Redis**.
- **Cơ chế xả hàng:** Khi bộ đếm toàn cục tăng lên, mọi người dùng có ID nhỏ hơn giá trị bộ đếm được phép đi vào website; vị trí ước lượng được tính bằng cách truy vấn số bản ghi chưa ra khỏi hàng có ID nhỏ hơn.
- **Ưu điểm:** Thứ tự rõ ràng, dễ ước lượng vị trí, kiến trúc quen thuộc với hệ sinh thái dịch vụ quản trị (*managed services*).
- **Hạn chế:** Phụ thuộc chặt (*vendor lock-in*) vào dịch vụ AWS (DynamoDB + ElastiCache), triển khai phức tạp, chi phí khó dự đoán dưới tải flash sale và khó đảm bảo hoàn toàn không có điểm lỗi đơn (*SPOF*) dù dùng dịch vụ quản trị [1].