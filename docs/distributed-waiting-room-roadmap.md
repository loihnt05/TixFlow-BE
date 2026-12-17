# Lộ trình Xây dựng Distributed Virtual Waiting Room (DVWR) cho TixFlow theo mô hình QPID + SWIM + TAG

- **Ngày ban hành:** 17/12/2026
- **Tài liệu nền tảng:** Josja Koopmans (2024), *"Distributed Virtual Waiting Room"*, Bachelor's Thesis in Computing Science, Radboud University (28/07/2024).
- **Mục tiêu định hướng mới:** Nâng cấp/chuyển hướng phân hệ Virtual Waiting Room của **TixFlow** từ mô hình hàng đợi tập trung trên một cụm Redis đơn lẻ (*Centralized Redis Lua FIFO*) sang **Phòng chờ ảo Phân tán không điểm lỗi đơn (*No-SPOF Distributed Virtual Waiting Room — DVWR*)** dựa trên **QPID + SWIM + TAG**, vẫn gắn kết chặt chẽ với lõi giao dịch đặt vé PostgreSQL ACID (`oversold = 0`), Keycloak OIDC, RabbitMQ Worker và giao diện Next.js hiện có.
- **Chiến lược kế thừa (Dual-Engine):** Giữ nguyên cài đặt **Redis Lua FIFO** đã hoàn thành (`WaitingRoom:Engine = RedisFifo`) làm **nhánh đối chứng cơ sở (*Baseline Comparator*)** và xây dựng nhánh mới **`WaitingRoom:Engine = DistributedQpid`** làm kiến trúc mục tiêu chính. Nhờ đó, TixFlow có thể thực nghiệm so sánh định lượng **3 chế độ** trên cùng một nền tảng: `(1) Disabled` vs `(2) Centralized Redis FIFO` vs `(3) Distributed QPID + SWIM + TAG`.

---

## 1. Tổng quan Chuyển dịch Kiến trúc

### 1.1. Kiến trúc 4 thành phần (theo Koopmans 2024, Mục 4.1) tích hợp vào TixFlow

```text
[Users (Browser / k6)]
        │  HTTPS (Join / CheckIn / Leave / Hold)
        ▼
┌───────────────────────────────────────────────────────────────────────────┐
│  INTERFACE LAYER (TixFlow Frontend Next.js + TixFlow.Api Router/Gateway)  │
│  - Next.js Waiting Room UI (lưu Ticket ký mật mã, vị trí đơn điệu, ETA)   │
│  - Sticky Router theo ticket.node_id + tự động failover sang node ngẫu    │
│    nhiên khi node cũ sập (re-queue minh bạch theo join_time đã ký)        │
│  - Hold Gate tại POST /api/v1/holds & AI /confirm-hold (xác minh Pass)    │
└───────────────┬──────────────────────────────────────────┬────────────────┘
                │ Inter-cluster HTTP / gRPC                │ ACID Booking
                ▼                                          ▼
┌─────────────────────────────────────────┐   ┌─────────────────────────────┐
│  WAITING ROOM CLUSTER (N >= 1 Nodes)    │   │  TIXFLOW CORE WEBSITE/API   │
│  TixFlow.WaitingRoom.Node (.NET 8)      │   │  - Booking / Hold (10m TTL) │
│  - In-memory Local Priority Queue       │   │  - PostgreSQL 16 (oversold  │
│  - QPID Rooted Spanning Tree + Weight   │   │    = 0, Idempotency Ledger) │
│    Table + Lazy Update / findRoot       │   │  - Orders / Mock Payment    │
│  - TAG Tree Aggregation & Root Eviction │   │  - RabbitMQ Outbox/Inbox    │
│  - Simplified SWIM (Round-Robin Ping)   │   │  - QR Tickets & Check-in    │
│  - Dynamic Spanning Tree Membership     │   │  - AI Assistant (4 Tools)   │
└─────────────────────────────────────────┘   └─────────────────────────────┘
```

### 1.2. Bảng đối chiếu chuyển đổi từ Kiến trúc cũ sang Kiến trúc DVWR mới

| Khía cạnh | Kiến trúc cũ (`RedisFifo` — giữ làm Baseline) | Kiến trúc mới (`DistributedQpid` — Mục tiêu chính) |
|---|---|---|
| **Cấu trúc hàng đợi** | 1 Redis Sorted Set dùng chung (`INCR` + Lua) | **QPID** phân tán trên cây khung có gốc (*rooted spanning tree*); mỗi node giữ local priority queue trong RAM (*item locality*, không giới hạn bởi RAM 1 node) |
| **Điểm lỗi đơn (SPOF)** | Redis là điểm điều phối tập trung (lỗi Redis → fail-closed `503`) | **Không có SPOF** ở tầng hàng chờ: bất kỳ node nào sập (miễn còn $\ge 1$ node sống), SWIM phát hiện, cây khung tự nối lại và client tự re-queue giữ nguyên vị trí bằng `Ticket` đã ký |
| **Trọng số & Thứ tự công bằng** | `sequence` tăng đơn điệu trên Redis ($\tau_{\text{server}} = 0$) | Bộ ba **`(join_time, ticket_id, node_id)`**; Relaxed FIFO với mục tiêu **Normalized Kendall-Tau $\tau \le 0{,}005$** |
| **Định danh & Bảo mật phiên** | `queueId` trên Redis + `AdmissionToken` (DataProtection) | **`Ticket`** (khi chờ) & **`Pass`** (khi đã xả) ký mật mã (HMAC-SHA256 / Ed25519 dùng khóa chung của cụm); client gửi lại `Ticket` mỗi nhịp `CheckIn` và nhận `Ticket` mới |
| **Cơ chế xả hàng (Eviction)** | `WaitingRoomController` trên các API replica chạy Lua `GrantNext` theo ngân sách Redis | **TAG Tree Aggregation** kích hoạt đồng thời theo chu kỳ, chỉ chạy tại **QPID Root** (0 hoặc 1 root); đếm tổng `(active_passes, waiting_tickets)` và gọi `deleteMin` đúng `min(waiting, desired - active)` lần |
| **Phát hiện lỗi & Scale cụm** | API replica stateless, phụ thuộc Redis cố định | **Simplified SWIM** (Round-Robin Probe Target Selection, direct broadcast) + **Dynamic Spanning Tree Membership** thêm/xóa node trực tuyến không cần dừng hàng chờ |
| **Kiểm chứng hệ thống** | Testcontainers + k6 trên 3 API replica | 2 tầng chuẩn học thuật: **(1) Deterministic Simulation Testing (DST)** 1ms-tick trên 27 tổ hợp × 1.000 lượt lặp + **(2) Live Multi-Node Testing** (3 / 8 / 16 node) + **3-way k6 Benchmark** |
| **Tích hợp đặc thù TixFlow** | Gắn chặt `eventSessionId`, Hold TTL 10 phút, Adaptive Phase 08 & AI Phase 09A | **Kế thừa & nâng tầm:** phân vùng cụm theo `eventSessionId`, ánh xạ `Pass` sang Hold Gate + `Idempotency-Key`, giữ Hold TTL cố định 10 phút, và tích hợp **Bộ điều tiết lưu lượng kiểm soát bằng AI** tự động nhận diện chế độ **Lưu lượng cao / Lưu lượng thấp** để đóng/mở *Fast-path User Slots*, co giãn `desired_user_count` của TAG và điều chỉnh nhịp `next_refresh_time` |

---

