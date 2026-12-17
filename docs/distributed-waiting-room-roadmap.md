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

