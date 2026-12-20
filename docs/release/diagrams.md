# Sơ đồ hiện trạng

Cập nhật: **20/12/2026**. Các sơ đồ rút gọn phục vụ báo cáo và thuyết trình, không thay schema đầy đủ. Tên bảng đối chiếu `database/init/001_initial_schema.sql` và migrations `002`–`019`. Hạ tầng production (`docker-compose.production.yml`, gồm cụm 3 nút DVWR và 14 panel Grafana) là cấu hình đã kiểm chứng cục bộ, chưa phải sơ đồ một VPS đã nghiệm thu thực tế.

## Hình 1 — Thành phần và ranh giới dữ liệu (Dual-Engine DVWR + Core Booking)

```mermaid
flowchart LR
  Browser[Browser Next.js] --> Nginx[Nginx HTTPS / LB]
  Browser --> KC[Keycloak OIDC]
  Nginx --> FE[Next.js standalone]
  Nginx --> API[ASP.NET Core API + Sticky Router]
  API <--> DVWR["Cụm DVWR 3..16 nút (QPID + SWIM + TAG)"]
  API --> Redis[(Redis 7.4 Baseline / Quota)]
  API --> DB[(PostgreSQL 16 ACID)]
  KC --> KDB[(PostgreSQL Keycloak)]
  API --> AI[OpenAI provider tùy chọn]
  Worker[Worker] --> DB
  Worker <--> MQ[RabbitMQ]
  Prom[Prometheus] --> API
  Prom --> DVWR
  Grafana[Grafana 14 panels] --> Prom
```

Nguồn: `docker-compose.production.yml`, `docker-compose.dvwr.scale.yml`, `src/TixFlow.Api/Program.cs`, `src/TixFlow.WaitingRoom.Node/Program.cs`. PostgreSQL là nguồn sự thật quyết định tồn kho (`oversold = 0`); cụm `TixFlow.WaitingRoom.Node` chạy QPID + SWIM + TAG phân tán không điểm lỗi đơn (`DistributedQpid`), còn Redis giữ vai trò nhánh đối chứng cơ sở (`RedisFifo`) và quota tùy chọn ([ADR 002](../adr/002-redis-rebuildable-data.md)). Prometheus thu thập cả `/internal/metrics` của API lẫn từng nút DVWR.

## Hình 2 — ERD nghiệp vụ rút gọn

```mermaid
erDiagram
  users ||--o{ holds : owns
  users ||--o{ orders : owns
  events ||--o{ event_sessions : schedules
  event_sessions ||--o| waiting_room_policies : configures
  event_sessions ||--o{ waiting_room_admission_decisions : logs
  event_sessions ||--o{ ticket_types : offers
  ticket_types ||--|| ticket_inventories : counts
  holds ||--o{ hold_items : contains
  ticket_types ||--o{ hold_items : reserves
  holds ||--o| orders : checks_out
  orders ||--o{ order_items : contains
  orders ||--o{ payments : attempts
  order_items ||--o{ tickets : issues
  seats ||--o{ seat_allocations : history
  holds ||--o{ seat_allocations : reserves
```

Outbox, inbox, idempotency, audit và projection không vẽ để giữ hình dễ đọc. Một ghế có nhiều allocation lịch sử nhưng chỉ một allocation Held/Sold theo unique index. Bảng `holds` lưu thêm `admission_queue_id` (migration `017`) để đối soát và dựng lại active lease của Waiting Room sau khi Redis khởi động lại.

## Hình 3 — Payment và phát hành vé

```mermaid
sequenceDiagram
  actor Customer
  participant API
  participant PG as PostgreSQL
  participant Worker
  participant MQ as RabbitMQ
  Customer->>API: Hold (Idempotency-Key + X-Admission-Token)
  API->>PG: Transaction, khóa thứ tự, conditional reserve
  PG-->>API: Commit hold + ledger
  API-->>Customer: Hold ID + deadline
  Customer->>API: Checkout, payment mock
  API->>PG: Order/payment idempotent
  Note over API,PG: Simulator/callback settlement kiểm tra lại state
  API->>PG: Commit Paid + OrderPaid outbox
  Worker->>PG: Claim outbox bằng lease
  Worker->>MQ: Persistent publish + confirm
  MQ->>Worker: Deliver (có thể lặp)
  Worker->>PG: Transaction inbox + tickets
  PG-->>Worker: Commit
  Worker->>MQ: ACK
  Customer->>API: GET tickets/QR
```

Nguồn: Orders module, [phase 7](../phase-7-worker-tickets.md). Expiry chạy riêng trong Worker, khóa và kiểm tra trạng thái trước hoàn tồn; không phụ thuộc broker đang sẵn sàng.

## Hình 4 — Assistant và sự xác nhận

```mermaid
sequenceDiagram
  actor Customer
  participant UI
  participant Assistant
  participant Catalog
  participant Booking
  Customer->>UI: Nhập nhu cầu
  UI->>Assistant: Message + Customer JWT
  Assistant->>Catalog: Typed search/detail/availability
  Catalog-->>Assistant: Dữ liệu hiện tại
  Assistant-->>UI: Proposal + protected confirmation token
  Note over Assistant,Booking: Prepare chưa giữ tồn, model không có payment tool
  Customer->>UI: Xác nhận giữ vé
  UI->>Assistant: confirmed=true + token (+ admissionToken nếu có WR)
  Assistant->>Assistant: Kiểm tra subject/purpose/expiry
  Assistant->>Booking: Hold với JWT người dùng + stable key
  Booking->>Booking: Kiểm tra WR Gate, quote, quyền và tồn trong transaction
  Booking-->>UI: Hold hoặc conflict
```

Nguồn: `AssistantModule.cs`, `AssistantTokens.cs`, `AssistantBookingApi.cs`, Booking module. Nếu giá thay đổi trả `QUOTE_CHANGED`; nếu provider không sẵn sàng, UI hướng về catalog.

## Hình 5 — Virtual Waiting Room, Active Session và Adaptive Admission

```mermaid
sequenceDiagram
  actor Customer
  participant API as API Replica + Hold Gate
  participant Redis as Redis Lua (Queue & Active Leases)
  participant Ctrl as WaitingRoomController
  participant PG as PostgreSQL
  Customer->>API: POST /waiting-room/join (JWT + optional Turnstile)
  API->>Redis: Lua Join (quota + INCR sequence + ZADD)
  Redis-->>API: queueId + positionEstimate + pollAfterMs
  API-->>Customer: Waiting (3-5s poll + jitter)
  loop Mỗi cửa sổ cấp lượt
    Ctrl->>PG: Đọc policy, active holds & Worker metrics
    Ctrl->>Redis: Reconcile active leases + Adaptive budget + Lua GrantNext
    Note over Ctrl,Redis: Kiểm tra ZCARD(wr:active) < maxConcurrentAdmissions
  end
  Customer->>API: GET /waiting-room/status?queueId=...
  API->>Redis: Đọc trạng thái & gia hạn TTL
  API-->>Customer: Admitted + DataProtection AdmissionToken (TTL 2m)
  Customer->>API: POST /holds (X-Admission-Token + Idempotency-Key)
  API->>Redis: BindIntent (Admitted -> Bound 60s, fail-closed nếu Redis lỗi)
  API->>PG: ACID Hold transaction (lưu admission_queue_id)
  API->>Redis: Activate (Bound -> Active tới đúng holds.expires_at_utc)
  Note over Customer,Redis: Hoàn tất thanh toán / hủy / hết hạn -> Release khớp holdId
```

Nguồn: [virtual-waiting-room-formal-spec-and-analysis.md](../virtual-waiting-room-formal-spec-and-analysis.md), [Phase 07](../phase-7-waiting-room-active-session.md), [Phase 08](../phase-8-adaptive-admission.md).

## Hình 6 — Phòng chờ ảo Phân tán DVWR (QPID + SWIM + TAG + AI Control & Failover)

```mermaid
sequenceDiagram
  actor Customer
  participant API as TixFlow.Api Sticky Router + AI Regulator
  participant N1 as DVWR Node 1 (QPID Root)
  participant N2 as DVWR Node 2
  participant PG as PostgreSQL ACID
  Customer->>API: POST /waiting-room/join (JWT)
  alt Chế độ Low Traffic (AI cấp Fast-Path Slots)
    API->>N2: /cluster/join
    N2-->>API: FastPathGranted + Signed Pass (HMAC-SHA256)
    API-->>Customer: Direct AdmissionToken (giảm 133x chờ)
  else Chế độ Normal / HighSurge (Xếp hàng QPID)
    API->>N2: /cluster/join
    N2-->>API: Signed Ticket (joinTimeMs, nodeId=2)
    loop TAG Eviction & SWIM Heartbeat
      N1->>N2: TAG AggregateRequest + Dissemination (Histogram + FastPath)
      N2-->>N1: TAG AggregateResponse (active, waiting, histogram)
      N1->>N2: QPID DeleteMin (xả đúng min(waiting, desired - active))
    end
    Note over N2: Nếu Node 2 sập -> SWIM phát hiện, cây khung nối lại
    Customer->>API: GET /waiting-room/status (X-Waiting-Room-Ticket)
    API->>N1: Failover CheckIn (re-queue giữ nguyên joinTimeMs đã ký)
    N1-->>API: Admitted + Signed Pass (X-Admission-Token)
  end
  Customer->>API: POST /holds (X-Admission-Token + Idempotency-Key)
  API->>PG: Verify Pass + ACID Hold (oversold = 0)
```

Nguồn: [distributed-waiting-room-roadmap.md](../distributed-waiting-room-roadmap.md), [dvwr-live-benchmark.md](../reports/dvwr-live-benchmark.md), [dvwr-phase10-acceptance-evidence-20261220.md](../reports/dvwr-phase10-acceptance-evidence-20261220.md).