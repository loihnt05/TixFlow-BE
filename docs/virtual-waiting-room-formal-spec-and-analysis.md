# Đặc tả Hình thức, Mô hình Công bằng và Phân tích Tính đúng đắn của Virtual Waiting Room trong TixFlow

- **Ngày biên soạn:** 14/12/2026
- **Mục đích:** Bổ sung nền tảng đặc tả hình thức (*formal specification*), định nghĩa toán học cho tính công bằng (*fairness*), giả định môi trường (*environment assumptions*), phân tích tính đúng đắn (*correctness analysis*) và cấu trúc dữ liệu mật mã cho phân hệ **Virtual Waiting Room & Admission Control** của TixFlow — lấp đầy khoảng trống lý thuyết được đối chiếu từ luận văn *Distributed Virtual Waiting Room* (Koopmans, 2024) và mã nguồn thực tế của TixFlow đến giai đoạn Phase 09A.
- **Tài liệu liên quan:** [Tổng quan nghiên cứu & Tài liệu tham khảo](related-work-and-bibliography.md), [Hiện trạng Virtual Waiting Room](virtual-waiting-room-tixflow.md), [Phase 07 Active Session](phase-7-waiting-room-active-session.md), [Phase 08 Adaptive Admission](phase-8-adaptive-admission.md), [Đặc tả AI dự báo tải](ai-predictive-admission-spec.md).

---

## 1. Đặt vấn đề và Định nghĩa Virtual Waiting Room

Trong các hệ thống đặt vé sự kiện trực tuyến, lưu lượng truy cập tại thời điểm mở bán (*Flash Sale / High-Demand Ticket Drop*) thường tăng đột biến gấp nhiều lần sức chịu tải của cơ sở dữ liệu giao dịch. Tương tự mô hình đặc tả của Koopmans (2024, Mục 2.1), một **Virtual Waiting Room (phòng chờ ảo)** đứng trước điểm nghẽn tài nguyên để chuyển phần lưu lượng vượt ngưỡng vào một hàng đợi có trật tự và điều tiết tốc độ cấp quyền đi vào hệ thống lõi.

Tuy nhiên, khác với mô hình phòng chờ tổng quát đứng trước một website bất kỳ (*website-agnostic*) trong Koopmans (2024), **TixFlow** triển khai phòng chờ ảo ở **mức từng suất diễn (`eventSessionId`)** gắn trực tiếp với giao dịch giữ chỗ (`POST /api/v1/holds`). Sự tách biệt trách nhiệm trong TixFlow được định nghĩa rõ:

- **Hàng chờ ảo (Redis + Waiting Room Controller):** quyết định *thứ tự*, *tốc độ cấp lượt* (`maxGrantsPerSecond` hoặc budget thích ứng) và *số phiên mua vé hoạt động đồng thời tối đa* (`maxConcurrentAdmissions`) được phép đi qua cổng tạo Hold.
- **Cơ sở dữ liệu nghiệp vụ (PostgreSQL ACID):** giữ vai trò *Single Source of Truth* quyết định tồn kho cuối cùng (`GeneralAdmission` và `ReservedSeating`), giá vé snapshot và bất biến `oversold = 0`. Vào được phòng chờ hoặc nhận `AdmissionToken` **không đồng nghĩa đã giữ được vé**.