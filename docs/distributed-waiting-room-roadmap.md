# Lộ trình Xây dựng Distributed Virtual Waiting Room (DVWR) cho TixFlow theo mô hình QPID + SWIM + TAG

- **Ngày ban hành:** 17/12/2026
- **Tài liệu nền tảng:** Josja Koopmans (2024), *"Distributed Virtual Waiting Room"*, Bachelor's Thesis in Computing Science, Radboud University (28/07/2024).
- **Mục tiêu định hướng mới:** Nâng cấp/chuyển hướng phân hệ Virtual Waiting Room của **TixFlow** từ mô hình hàng đợi tập trung trên một cụm Redis đơn lẻ (*Centralized Redis Lua FIFO*) sang **Phòng chờ ảo Phân tán không điểm lỗi đơn (*No-SPOF Distributed Virtual Waiting Room — DVWR*)** dựa trên **QPID + SWIM + TAG**, vẫn gắn kết chặt chẽ với lõi giao dịch đặt vé PostgreSQL ACID (`oversold = 0`), Keycloak OIDC, RabbitMQ Worker và giao diện Next.js hiện có.
- **Chiến lược kế thừa (Dual-Engine):** Giữ nguyên cài đặt **Redis Lua FIFO** đã hoàn thành (`WaitingRoom:Engine = RedisFifo`) làm **nhánh đối chứng cơ sở (*Baseline Comparator*)** và xây dựng nhánh mới **`WaitingRoom:Engine = DistributedQpid`** làm kiến trúc mục tiêu chính. Nhờ đó, TixFlow có thể thực nghiệm so sánh định lượng **3 chế độ** trên cùng một nền tảng: `(1) Disabled` vs `(2) Centralized Redis FIFO` vs `(3) Distributed QPID + SWIM + TAG`.

---

