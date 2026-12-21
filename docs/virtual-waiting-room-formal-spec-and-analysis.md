# Đặc tả Hình thức, Mô hình Công bằng và Phân tích Tính đúng đắn của Virtual Waiting Room trong TixFlow

- **Ngày biên soạn:** 14/12/2026 · **Cập nhật định hướng kiến trúc DVWR:** 17/12/2026
- **Mục đích:** Cung cấp nền tảng đặc tả hình thức (*formal specification*), định nghĩa toán học cho tính công bằng (*fairness*), giả định môi trường (*environment assumptions*), phân tích tính đúng đắn (*correctness analysis*) và cấu trúc dữ liệu mật mã cho phân hệ **Virtual Waiting Room & Admission Control** của TixFlow. Từ ngày **17/12/2026**, ngoài nhánh **Redis Lua FIFO (`RedisFifo`, Phase 06–09A)** được phân tích bên dưới (giữ làm *Baseline Comparator*), dự án chính thức xây dựng nhánh mục tiêu **Distributed Virtual Waiting Room (`DistributedQpid`: QPID + SWIM + TAG)** theo đúng mô hình Koopmans (2024) — xem lộ trình 10 phase (gồm pha benchmark kiểm chứng số liệu nhanh bằng Rust) tại [distributed-waiting-room-roadmap.md](distributed-waiting-room-roadmap.md).
- **Tài liệu liên quan:** [Lộ trình DVWR (`DVWR-P1..P10`)](distributed-waiting-room-roadmap.md), [Tổng quan nghiên cứu & Tài liệu tham khảo](related-work-and-bibliography.md), [Hiện trạng Virtual Waiting Room](virtual-waiting-room-tixflow.md), [Phase 07 Active Session](phase-7-waiting-room-active-session.md), [Phase 08 Adaptive Admission](phase-8-adaptive-admission.md), [Đặc tả AI dự báo tải](ai-predictive-admission-spec.md).

---

## 1. Đặt vấn đề và Định nghĩa Virtual Waiting Room

Trong các hệ thống đặt vé sự kiện trực tuyến, lưu lượng truy cập tại thời điểm mở bán (*Flash Sale / High-Demand Ticket Drop*) thường tăng đột biến gấp nhiều lần sức chịu tải của cơ sở dữ liệu giao dịch. Tương tự mô hình đặc tả của Koopmans (2024, Mục 2.1), một **Virtual Waiting Room (phòng chờ ảo)** đứng trước điểm nghẽn tài nguyên để chuyển phần lưu lượng vượt ngưỡng vào một hàng đợi có trật tự và điều tiết tốc độ cấp quyền đi vào hệ thống lõi.

Tuy nhiên, khác với mô hình phòng chờ tổng quát đứng trước một website bất kỳ (*website-agnostic*) trong Koopmans (2024), **TixFlow** triển khai phòng chờ ảo ở **mức từng suất diễn (`eventSessionId`)** gắn trực tiếp với giao dịch giữ chỗ (`POST /api/v1/holds`). Sự tách biệt trách nhiệm trong TixFlow được định nghĩa rõ:

- **Hàng chờ ảo (Redis + Waiting Room Controller):** quyết định *thứ tự*, *tốc độ cấp lượt* (`maxGrantsPerSecond` hoặc budget thích ứng) và *số phiên mua vé hoạt động đồng thời tối đa* (`maxConcurrentAdmissions`) được phép đi qua cổng tạo Hold.
- **Cơ sở dữ liệu nghiệp vụ (PostgreSQL ACID):** giữ vai trò *Single Source of Truth* quyết định tồn kho cuối cùng (`GeneralAdmission` và `ReservedSeating`), giá vé snapshot và bất biến `oversold = 0`. Vào được phòng chờ hoặc nhận `AdmissionToken` **không đồng nghĩa đã giữ được vé**.
---

## 2. Đặc tả Giao diện Thao tác và Cấu trúc Dữ liệu Mật mã

### 2.1. Đối chiếu các thao tác giao diện (Interface Operations)

Koopmans (2024, Mục 2.1) mô hình hóa phòng chờ ảo bằng 3 thao tác cơ bản (`Join`, `Check in`, `Leave`) và 2 cấu trúc dữ liệu có chữ ký mật mã (`Ticket` khi đang chờ, `Pass` khi đã vào website). TixFlow ánh xạ và mở rộng mô hình này để phù hợp với giao dịch giữ chỗ có tính nguyên tử và chống gửi lặp (*idempotency*):

| Thao tác theo Koopmans (2024) | Thao tác tương ứng trong TixFlow | Route API thực tế | Mục đích & Hành vi chính |
|---|---|---|---|
| **Join** | **Join Queue** | `POST /api/v1/waiting-room/join` | Xác thực JWT `Customer`; kiểm tra quota chống lạm dụng & Turnstile (nếu bật); cấp `sequence` tăng đơn điệu phía server trên Redis (`INCR`). Nếu user đã có entry đang hiệu lực cho suất diễn đó, trả lại chính entry cũ (giữ nguyên vị trí FIFO). |
| **Check in** (polling định kỳ) | **Status Poll** | `GET /api/v1/waiting-room/status?queueId=...` | Gia hạn TTL chờ (5 phút) cho entry; trả trạng thái hiện tại, `positionEstimate`, nhịp hỏi ổn định `pollAfterMs` (3.000–5.000 ms theo `queueId`, client cộng thêm jitter 0–500 ms) và phát hành `admissionToken` khi trạng thái chuyển sang `Admitted`. |
| *(Rời hàng tự nguyện)* | **Abandon Queue** | `DELETE /api/v1/waiting-room/{queueId}` | Đánh dấu entry là `Abandoned`, gỡ khỏi hàng chờ và giải phóng ngay slot nếu entry đang giữ grant chưa dùng. |
| **Leave** (nhận `Pass`) | **Admission Gate tại Hold** | `POST /api/v1/holds` *(header `X-Admission-Token` + `Idempotency-Key`)* | Xác minh `AdmissionToken`, ràng buộc 1-1 với một *booking intent* (`idempotencyKeyHash` + `requestHash`), chuyển trạng thái lease từ `Admitted` → `Bound` (60s) → `Active` (đúng hạn Hold trên PostgreSQL). |
| **Request site & refresh Pass** | **Active Session Heartbeat** | `POST /api/v1/waiting-room/active/{holdId}/heartbeat` | Xác nhận quyền sở hữu và hạn cố định `expiresAtUtc` của Hold; dựng lại lease nếu thiếu trên Redis. Khác với `Pass` tự gia hạn vô hạn của Koopmans, heartbeat của TixFlow **không kéo dài deadline Hold** để tránh chiếm giữ tồn kho vô thời hạn. |
### 2.2. Cấu trúc dữ liệu & Đối chiếu với `Ticket` / `Pass`

Các cấu trúc dữ liệu thực tế trong mã nguồn TixFlow (`IWaitingRoomStore.cs`, `AdmissionTokens.cs`, `WaitingRoomPolicy.cs`) được chuẩn hóa như sau:

1. **`QueueEntrySnapshot`** *(tương đương mở rộng của `Ticket` trong Koopmans, Phụ lục A.1.1)*:
   - `QueueId (Guid)`: định danh duy nhất của lượt xếp hàng.
   - `EventSessionId (Guid)`: phạm vi suất diễn (mỗi suất diễn có hàng đợi và policy độc lập).
   - `Status (string)`: trạng thái vòng đời (`Waiting`, `Admitted`, `Bound`, `Active`, `Consumed`, `Completed`, `Expired`, `Abandoned`, `Rejected`).
   - `Sequence (long)`: số thứ tự FIFO nguyên tử cấp bởi Redis `INCR` (thay cho đồng hồ cục bộ của node như trong QPID).
   - `JoinedAtUnixMs (long)`: mốc thời gian gia nhập theo đồng hồ server.
   - `ExpiresAtUnixMs (long)`: hạn hiệu lực hiện hành (5 phút TTL chờ hoặc 2 phút TTL grant).
   - `PositionEstimate (long?)`: vị trí ước lượng trong hàng đợi (`ZRANK` trên Sorted Set Redis — chính xác hơn phép nhân `local_pos * N` ở Koopmans Mục 9.1).
   - `GrantId (Guid?)`: định danh lượt cấp quyền khi chuyển sang `Admitted`.
2. **`AdmissionClaim` / `AdmissionToken`** *(được bảo vệ bằng `Microsoft.AspNetCore.DataProtection` với purpose `"TixFlow.WaitingRoom.Admission.v1"`, tương đương `Pass` có chữ ký mật mã trong Koopmans, Phụ lục A.1.2)*:
   - `Subject (string)`: định danh OIDC `sub` của Customer (chống đánh cắp token dùng cho tài khoản khác).
   - `EventSessionId (Guid)`: chống dùng token của suất diễn A sang suất diễn B.
   - `QueueId (Guid)` & `GrantId (Guid)`: liên kết chặt với bản ghi trạng thái trên Redis để chống tái sử dụng sau khi hết hạn hoặc đã giải phóng.
   - `Nonce (Guid)`: giá trị ngẫu nhiên duy nhất cho mỗi lần phát hành token.
   - `IssuedAtUtc`, `ExpiresAtUtc (DateTimeOffset)`: cửa sổ hiệu lực ngắn (2 phút).
3. **`WaitingRoomLease`** *(bản ghi trong Sorted Set `wr:active:{eventSessionId}`)*:
   - Lưu `QueueId`, `HoldId?`, `Status` (`Admitted` / `Bound` / `Active`) và `ExpiresAtUnixMs` làm score trong Redis Sorted Set, cho phép dọn dẹp lease quá hạn và kiểm tra sức chứa `ZCARD` trong một thao tác Lua nguyên tử.

4. **`WaitingRoomPolicy`** *(lưu bền vững trong PostgreSQL, bảng `waiting_room_policies`)*:
   - `State`: `Disabled` | `Active` | `Paused` | `Closed` (mặc định `Disabled`).
   - `MaxGrantsPerSecond` (`1..1000`), `MaxConcurrentAdmissions` (`1..100000`, mặc định `500`), `AdaptiveEnabled` (mặc định `false`), `Version` (tăng đơn điệu phục vụ optimistic concurrency và audit log).
---

## 3. Đặc tả Tính Công bằng (Fairness) và Độ tin cậy

### 3.1. Độ đo công bằng: Khoảng cách Kendall-Tau chuẩn hóa ($\tau$)

Theo Kendall (1938) và đặc tả chính thức của Koopmans (2024, Mục 2.2), tính công bằng của một phòng chờ ảo đo mức độ trùng khớp giữa **thứ tự người dùng gia nhập hàng chờ** ($L_{\text{in}}$) và **thứ tự người dùng được cấp quyền rời hàng chờ** ($L_{\text{out}}$). Độ lệch so với thứ tự FIFO lý tưởng được lượng hóa bằng **khoảng cách Kendall-Tau chuẩn hóa** (*normalized Kendall-Tau / bubble-sort distance*):

$$
\tau(L_{\text{in}}, L_{\text{out}}) = \frac{\left|\left\{(i, j) \;\middle|\; i < j,\; \big(\pi_{\text{in}}(i) - \pi_{\text{in}}(j)\big)\big(\pi_{\text{out}}(i) - \pi_{\text{out}}(j)\big) < 0\right\}\right|}{\binom{n}{2}}
$$

trong đó:
- $n$ là số người dùng hoàn tất quy trình từ `Join` đến khi được `Admitted` (xả khỏi hàng chờ);
- Tử số đếm tổng số **cặp nghịch thế** (*discordant pairs*), tương đương số phép hoán đổi hai phần tử kề nhau tối thiểu trong thuật toán *bubble sort* để đưa thứ tự ra về đúng thứ tự vào;
- $\tau \in [0, 1]$, trong đó $\tau = 0$ biểu diễn **FIFO nghiêm ngặt tuyệt đối** (*strict FIFO*) và $\tau$ càng nhỏ thì mức độ công bằng càng cao. Độ đo này phạt nặng các sai lệch đẩy người đến sớm xuống xa phía sau, phù hợp với tâm lý công bằng của người mua vé.
### 3.2. Phân tích tính công bằng của TixFlow so với mô hình Relaxed FIFO

| Khía cạnh | Koopmans (2024) — QPID phân tán | TixFlow — Redis Lua FIFO tập trung điều phối |
|---|---|---|
| **Mục tiêu thiết kế** | Relaxed FIFO có cận trên $\tau \le 0{,}005$ | **Strict FIFO** ($\tau = 0$) trong vận hành chuẩn trên Redis |
| **Cơ chế gán thứ tự** | Bộ ba `(join_time, ticket_id, node_id)` trên từng node độc lập | Số thứ tự `sequence` nguyên tử cấp bởi Redis `INCR` kết hợp `ZADD` trên một Sorted Set dùng chung |
| **Cơ chế xả hàng** | `deleteMin` duyệt cây khung QPID đến root, có trễ lan truyền `update`/`findRoot` nên phát sinh đảo thứ tự nhẹ khi tải thấp hoặc thay đổi thành viên | Lua script `GrantNext` đọc phần tử có `sequence` nhỏ nhất trong Sorted Set nguyên tử trong một lệnh Redis đơn luồng |
| **Sai lệch $\tau$ thực tế** | Thực đo mô phỏng: $\tau \in [3{,}01 \times 10^{-5},\; 8{,}43 \times 10^{-4}]$ (100–2.500 user, 0–5 node fail) | **$\tau = 0$ theo thứ tự `sequence` cấp tại Redis** khi không có lỗi mất dữ liệu Redis; sai lệch quan sát phía client chỉ có thể xuất hiện ở tầng mạng trước khi request chạm Redis (thứ tự đến mạng khác thứ tự `INCR` vài mili-giây) hoặc khi người dùng hết hạn TTL chờ/grant phải xếp hàng lại |
| **Giữ vị trí khi reconnect** | Dựa trên `join_time` ký trong `Ticket`, chèn lại nếu node cũ sập | Mapping `subject → queueId` trên Redis trả lại đúng `QueueEntry` và `sequence` ban đầu trong thời hạn TTL |

> **Ghi chú trung thực về đo kiểm:** Bộ test tích hợp của TixFlow (`WaitingRoomTests`, `WaitingRoomResilienceTests`) hiện kiểm chứng trực tiếp **thứ tự FIFO tuyệt đối theo `sequence`** (kể cả qua nhiều API replica và sau Redis restart), nhưng **chưa tích hợp công thức tự động xuất chỉ số $\tau$ từ timestamp phía client k6** trong chiến dịch tải 5.000 người dùng. Việc bổ sung tính $\tau$ tự động trên tập raw k6 theo định nghĩa trên là hạng mục hoàn thiện cụ thể được ghi nhận ở Mục 6.
### 3.3. Yêu cầu về sức chứa và độ tin cậy

Tương ứng với 3 ràng buộc hình thức của Koopmans (2024, Mục 2.2), TixFlow khóa 3 ràng buộc vận hành riêng phù hợp với giao dịch đặt vé có ràng buộc tồn kho cứng:

1. **Công bằng FIFO:** Mọi grant phát hành cho các entry đang chờ hợp lệ phải tuân theo thứ tự `sequence` tăng dần ($\tau_{\text{server}} = 0$).
2. **Kiểm soát sức chứa phiên hoạt động (`ActiveUsers <= maxConcurrentAdmissions`):** Tổng số slot ở các trạng thái `Admitted`, `Bound` và `Active` trên cùng một suất diễn không bao giờ vượt quá `maxConcurrentAdmissions` (mặc định 500), đồng thời tốc độ cấp mới không vượt quá `effectiveGrantsPerSecond` (từ policy tĩnh, bộ điều tiết thích ứng hoặc giới hạn dự báo).
3. **An toàn khi lỗi (*Fail-Closed*) thay vì hy sinh tính đúng:** Khác với hệ thống không có SPOF thuần in-memory như QPID, TixFlow chấp nhận Redis là lớp điều phối chia sẻ và thiết kế **ranh giới lỗi đóng kín (fail-closed)** khi Redis không sẵn sàng: cổng tạo Hold trả `503 WAITING_ROOM_UNAVAILABLE` + `Retry-After` thay vì mở đường tắt đánh sập PostgreSQL, đồng thời từ chối chuyển policy sang `Active` khi Redis lỗi nhưng vẫn cho phép chuyển sang `Paused` hoặc `Closed` để xử lý sự cố.
---

## 4. Giả định Môi trường và Mô hình Lỗi (Environment Assumptions)

Đối chiếu trực tiếp với Mục 2.3 của Koopmans (2024), bảng dưới đây nêu rõ các giả định môi trường của TixFlow để tránh ngộ nhận khi đánh giá hoặc triển khai production:

| Giả định | Trong Koopmans (2024) | Trong TixFlow (thực tế triển khai) |
|---|---|---|
| **Mạng & Phân mảnh mạng** | Giả định không có *network partition*; mọi gói tin gửi tới node còn sống đều tới đích trong thời gian hợp lý. | Các API replica giao tiếp với một cụm/node Redis và PostgreSQL chung trong mạng nội bộ. TixFlow **không giả định mạng hoàn hảo ở phía client** (xử lý retry/timeout bằng `Idempotency-Key` và `payloadHash`), nhưng **chưa giải quyết split-brain đa vùng cho Redis**; diễn tập mất mạng thực tế trên hạ tầng triển khai vẫn là cổng mở của Phase 09. |
| **Mô hình lỗi nút (Failure Model)** | *Crash-stop* hoàn toàn (không lỗi một phần), sự cố hiếm gặp. | API replica và Worker là stateless, có thể dừng/khởi động lại bất kỳ lúc nào (được kiểm chứng trong `WaitingRoomResilienceTests`). Với lỗi một phần (chậm DB, Worker ngừng gửi metric, broker RabbitMQ lỗi), bộ điều tiết thích ứng Phase 08 phát hiện qua ngưỡng `Degraded`/`Stopped` và hạ budget về `0`. |
| **Đồng bộ đồng hồ (Clock Assumptions)** | Đồng hồ mọi node đồng bộ chặt và tăng đơn điệu. | **Không tin đồng hồ trình duyệt client.** Mọi deadline nghiệp vụ (`holds.expires_at_utc`, `orders`, `payments`) lấy theo đồng hồ PostgreSQL trong transaction; TTL hàng chờ và cửa sổ ngân sách lấy theo đồng hồ server/Redis. Để tránh lệch đồng hồ nhỏ giữa các API replica, việc quyết định budget và kiểm tra hết hạn lease thực hiện tập trung trong Redis Lua script. |
| **Bền vững trạng thái (Persistence)** | Toàn bộ dữ liệu giữ trong RAM node; mất entry thì client re-join bằng `Ticket` đã ký. | Trạng thái hàng chờ trong Redis là **trạng thái điều phối có thể dựng lại** ([ADR 002](adr/002-redis-rebuildable-data.md)); riêng liên kết phiên mua vé đang hoạt động (`holds.admission_queue_id`) được lưu bền trong PostgreSQL (migration `017`) để `PolicyLeaseReconciler` dựng lại toàn bộ lease active sau khi Redis restart trước khi cấp lượt mới. |
---

## 5. Phân tích Tính đúng đắn (Correctness Analysis)

Tương tự Chương 5 của Koopmans (2024) — nơi tác giả chứng minh tính bất biến của cây khung, duy nhất một nút gốc và tính đúng đắn của phép cộng dồn eviction — mục này trình bày lập luận tính đúng đắn cho **5 bất biến cốt lõi** của Virtual Waiting Room trong TixFlow.

### 5.1. Bất biến 1 — Thứ tự FIFO và Duy nhất mỗi chủ thể (*Single Active Entry per Subject*)

**Phát biểu:** Tại mọi thời điểm, với mỗi cặp `(eventSessionId, subject)`, tồn tại tối đa một `QueueEntry` ở trạng thái hoạt động (`Waiting` hoặc `Admitted`), và mọi quyết định chuyển từ `Waiting` sang `Admitted` đều chọn phần tử có `sequence` nhỏ nhất trong các phần tử còn hiệu lực.

**Lập luận đúng đắn:**
1. *Duy nhất khi Join:* Thao tác `JoinAsync` thực thi nguyên tử bằng Lua script trên Redis. Script kiểm tra khóa ánh xạ `subject → queueId` của suất diễn trước khi cấp `INCR sequence`. Nếu đã tồn tại `queueId` ở trạng thái `Waiting` hoặc `Admitted` chưa hết hạn, script chỉ gia hạn TTL và trả lại bản ghi cũ mà không tạo `sequence` mới. Vì Redis thực thi Lua đơn luồng nguyên tử (*single-threaded atomic execution*), hai request `Join` đồng thời từ cùng một `subject` tới hai API replica khác nhau được tuần tự hóa hoàn toàn, không thể sinh hai entry.
2. *Bảo toàn thứ tự FIFO khi Grant:* Hàng chờ lưu trong Sorted Set với score bằng `sequence`. Lua script `GrantNext` lấy phần tử đầu tập (score nhỏ nhất), bỏ qua/dọn sạch các phần tử đã hết hạn hoặc bị hủy, rồi chuyển phần tử hợp lệ đầu tiên sang `Admitted`. Do mọi API replica gọi cùng một Lua script trên cùng Sorted Set, thứ tự `Admitted` luôn tăng nghiêm ngặt theo `sequence`.
### 5.2. Bất biến 2 — Sức chứa phiên hoạt động có chặn trên (`ActiveUsers <= maxConcurrentAdmissions`)

**Phát biểu:** Với mọi suất diễn đang `Active`, tổng số slot đang giữ quyền ở các trạng thái `Admitted`, `Bound` và `Active` không bao giờ vượt quá `maxConcurrentAdmissions`, kể cả khi nhiều API replica cấp phát đồng thời hoặc sau khi Redis/API khởi động lại.

**Lập luận đúng đắn:**
1. *Cấp phát nguyên tử:* Trước khi cấp một grant mới, Lua script `GrantNext` dọn các thành viên có score `expiresAtUnixMs <= now` trong `wr:active:{eventSessionId}`, sau đó kiểm tra đồng thời hai điều kiện:
   - `ZCARD(wr:active:{eventSessionId}) < maxConcurrentAdmissions`
   - Ngân sách trong cửa sổ giây hiện tại (tĩnh hoặc thích ứng) còn dương.
   Chỉ khi cả hai thỏa mãn, script mới thêm `queueId` vào `wr:active:{eventSessionId}` với TTL 2 phút trong cùng một bước nguyên tử. Do đó $k$ replica gọi đồng thời không thể vượt trần `maxConcurrentAdmissions`.
2. *Chuyển tiếp bảo toàn slot (không giải phóng sớm, không rò slot):*
   - Khi client gửi `POST /api/v1/holds`, `BindIntentAsync` chuyển lease từ `Admitted` → `Bound` (TTL 60 giây) trong khi giữ nguyên phần tử trong `wr:active:{eventSessionId}`.
   - Khi transaction PostgreSQL commit Hold thành công (ghi `holds.admission_queue_id`), `ActivateAsync` cập nhật điểm hết hạn của chính phần tử đó sang đúng `holds.expires_at_utc` (`Active`). Nếu transaction thất bại, lease `Bound` tự hết hạn sau 60 giây.
   - Khi Hold bị hủy, hết hạn hoặc Order hoàn tất thanh toán, `ReleaseAsync` dùng Lua script **so khớp đúng `holdId`** trước khi xóa khỏi `wr:active:{eventSessionId}` — ngăn chặn việc một lệnh release lặp hoặc nhầm Hold giải phóng slot của phiên khác.
3. *Phục hồi sau restart:* Trước khi bất kỳ vòng controller nào gọi `GrantNext`, `PolicyLeaseReconciler` đọc các Hold đang `Active` (có `admission_queue_id`) từ PostgreSQL và gọi `RestoreAsync` để dựng lại các lease tương ứng trong `wr:active:{eventSessionId}`. Do đó tổng số slot được phục hồi **trước** khi cấp thêm lượt mới, duy trì bất biến sau restart Redis.
### 5.3. Bất biến 3 — Ràng buộc ý định đơn và Chống vượt cổng (*Single-Intent Binding & Anti-Bypass*)

**Phát biểu:** Một `AdmissionToken` hợp lệ chỉ có thể được sử dụng bởi đúng `subject` cho đúng `eventSessionId` và chỉ kích hoạt được tối đa **một** giao dịch giữ vé (`booking intent`), nhưng vẫn cho phép retry an toàn khi client mất kết nối.

**Lập luận đúng đắn:**
1. *Chống giả mạo & tráo đổi:* `AdmissionToken` được mã hóa và xác thực toàn vẹn bằng ASP.NET Data Protection (`TixFlow.WaitingRoom.Admission.v1`). Hold Gate giải mã và đối chiếu `claim.Subject == jwtSub`, `claim.EventSessionId == request.EventSessionId`, `claim.ExpiresAtUtc > now`.
2. *Ràng buộc ý định đơn:* `BindIntentAsync` lưu cặp `(idempotencyKeyHash, requestHash)` gắn với `(queueId, grantId)` trong Redis:
   - Nếu lần gọi đầu tiên, trạng thái chuyển từ `Admitted` → `Bound` và cho phép đi vào transaction Hold.
   - Nếu client retry cùng `Idempotency-Key` và cùng `requestHash`, gate cho phép phát lại (sau đó Idempotency Ledger trên PostgreSQL trả đúng kết quả đã commit).
   - Nếu client dùng lại token đó với `Idempotency-Key` mới hoặc `requestHash` khác, Lua script từ chối ngay tại biên.
3. *Chống vượt cổng API:* Kiểm tra gate nằm trực tiếp trong `BookingModule` (cả luồng đặt vé trực tiếp lẫn đường gọi từ AI Assistant `/confirm-hold`), không phụ thuộc vào UI frontend.
### 5.4. Bất biến 4 — An toàn Fail-Closed và Bất biến tồn kho (`oversold = 0`)

**Phát biểu:** Mọi sự cố của tầng Waiting Room (Redis mất kết nối, controller dừng, quyết định thích ứng quá hạn) không bao giờ làm vỡ bất biến tồn kho `0 <= held_quantity + sold_quantity <= total_quantity` và không mở đường tắt cho lưu lượng vượt cổng.

**Lập luận đúng đắn:**
1. *Fail-closed tại biên:* Khi policy của suất diễn khác `Disabled` và Redis không thể xác minh grant, Hold Gate trả `503 WAITING_ROOM_UNAVAILABLE` kèm `Retry-After` thay vì cho đi qua.
2. *Bảo vệ hai lớp độc lập:* Ngay cả khi policy bị tắt (`Disabled`) hoặc nhiều khách cùng được cấp quyền đồng thời (ví dụ 1.000 người qua cổng cho 50 vé cuối), tầng PostgreSQL vẫn áp dụng khóa theo thứ tự ID ổn định, conditional `UPDATE` cho vé GA và partial unique index cho ghế cố định (`SeatAllocation`). Vì vậy tính đúng đắn tồn kho (`oversold = 0`) **không phụ thuộc** vào tính đúng đắn của Redis.
### 5.5. Bất biến 5 — Ổn định điều tiết thích ứng và Dự báo có biên (*Adaptive & Predictive Control Safety*)

**Phát biểu:** Bộ điều tiết thích ứng (Phase 08) và bộ dự báo tải AI (Phase 09A) không thể tạo dao động vô hạn (*oscillation*), không thể tự ý nâng tốc độ vượt trần cấu hình và luôn nhường quyền cho tín hiệu an toàn tức thời.

**Lập luận đúng đắn:**
1. *Giảm nhanh – tăng chậm (AIMD / Hysteresis):* Khi phát hiện `Stopped` (Hold p95 $\ge 4.000$ ms, 5xx $\ge 20\%$, DB probe $\ge 1.500$ ms, outbox $\ge 60$ s, hoặc Worker/broker mất tín hiệu > 30 s), budget lập tức về `0`. Khi `Degraded`, budget giảm một nửa (tối thiểu `1`). Để phục hồi tăng tốc, hệ thống bắt buộc phải đi qua **3 cửa sổ `Healthy` liên tiếp**, và mỗi cửa sổ chỉ tăng tối đa **10%** `maxGrantsPerSecond`.
2. *Hết hạn an toàn (Stale-Safe):* Quyết định thích ứng trong Redis có hạn 15 giây; nếu quyết định quá cũ hoặc bị mất, Lua `GrantNext` trả `BUDGET` và ngừng cấp lượt mới.
3. *Biên an toàn của `BoundedAuto` (Phase 09A):* Công thức ràng buộc cứng:
   $$
   \text{effectiveRate} = \min\!\big(\text{clamp}(\text{candidateRate}_{\text{AI}},\, r_{\min},\, r_{\max}),\; \text{deterministicSafeRate}\big)
   $$
   Mức giảm tối đa do dự báo bị chặn cứng ở **20%** `maxGrantsPerSecond`, chỉ áp dụng khi chế độ được bật tường minh (`BoundedAutoEnabled=true`, mặc định `false`), model đã pin SHA-256, suất diễn nằm trong danh sách canary allowlist (1–10 suất diễn), hệ thống đang `Healthy` và có ít nhất 20 Hold/60 giây. Dự báo không bao giờ được tăng vượt `deterministicSafeRate` hoặc thay đổi `maxConcurrentAdmissions`.

---

## 6. Đối chiếu Phương pháp Kiểm chứng và Khoảng trống Nghiên cứu

Koopmans (2024, Chương 6) sử dụng chiến lược kiểm chứng hai tầng:
1. **Deterministic Simulation Testing (DST)** (lấy cảm hứng từ FoundationDB — Wilson, 2014): mô phỏng đồng hồ, mạng và bộ sinh ngẫu nhiên xác định theo `run ID`, chạy 27 tổ hợp cấu hình × 1.000 lượt lặp với sự cố thêm/xóa node để đo trực tiếp $\tau$ và chứng minh các bất biến QPID.
2. **Live Environment Testing:** triển khai các tiến trình thực giao tiếp qua HTTP trên máy chủ 2 vCPU / 8 GB RAM với 5.000 người dùng (tối đa 500 đồng thời) trên cấu hình 3, 8 và 16 node.

TixFlow cũng áp dụng chiến lược kiểm chứng đa tầng nhưng thiên về **hạ tầng tích hợp thực tế**:
- **Tầng 1 — Test tích hợp & chịu lỗi cô lập (Testcontainers PostgreSQL + Redis + RabbitMQ):** 156–157 test backend pass (gồm `WaitingRoomTests`, `WaitingRoomResilienceTests`, `WaitingRoomActiveSessionTests`, fault injection Phase 08).
- **Tầng 2 — Chiến dịch chịu tải HTTP thực tế bằng k6 (Phase 09):** 3 API replica qua Nginx (tài nguyên giới hạn rõ ràng), 3 cặp đối chứng Active/Disabled với 5.000 join / 1.000 admission / 50 vé + Soak Active 30 phút (1.000 arrival).
- **Tầng 3 — Chẩn đoán theo Correlation ID:** ghép log Nginx ↔ API ↔ `pg_stat_statements` cho 5.000 join và 11.268 status để bóc tách tail latency ([báo cáo chẩn đoán 05/12](reports/waiting-room-phase09-diagnostics-20261205.md)).

### Những điểm TixFlow kế thừa để hoàn thiện tiếp từ Koopmans (2024)
1. **Đo định lượng chỉ số Kendall-Tau ($\tau$) end-to-end trong k6:** Lưu cặp `(join_sent_ts, admitted_ts)` cho từng VU trong raw k6 để tính trực tiếp $\tau_{\text{e2e}}$ bên cạnh $\tau_{\text{server}} = 0$.
2. **Bổ sung Deterministic Simulation Testing (DST) cho vòng lặp Adaptive/Predictive Controller:** Kiểm thử hàng nghìn kịch bản nhiễu trễ mạng, mất gói, dao động tải và lỗi đồng thời tái lập 100% theo seed mà không phụ thuộc tốc độ Docker/Testcontainers.
3. **Chế độ không xếp hàng khi tải thấp (*Dynamic Activation*, Koopmans Mục 9.2):** Tự động cho đi thẳng (*fast-path*) khi lưu lượng thấp hơn ngưỡng an toàn và kích hoạt phòng chờ động khi phát hiện surge, giảm ma sát trải nghiệm người dùng so với việc bật `Active` thủ công.
4. **Ước lượng thời gian chờ (*ETA*) theo tốc độ xả thực tế (Koopmans Mục 9.1):** Kết hợp `ZRANK` với trung bình trượt của `effectiveGrantsPerSecond` để hiển thị thời gian chờ ước tính có khoảng tin cậy thay vì chỉ hiển thị vị trí ước lượng.
### Cập nhật triển khai bổ sung ngày 14/12/2026 (trên nhánh `RedisFifo` baseline)
- **Bộ tính công bằng Kendall-Tau ($O(n\log n)$):** Đã triển khai trong [KendallTauFairness.cs](../src/TixFlow.Application/WaitingRoom/KendallTauFairness.cs) và CLI hậu xử lý [Measure-WaitingRoomFairness.mjs](../scripts/Measure-WaitingRoomFairness.mjs) (5/5 Node tests pass) — được tái sử dụng trực tiếp cho `DVWR-P5` và `DVWR-P8`.
- **Giữ vị trí chờ đơn điệu & Ước lượng thời gian chờ (ETA):** Đã triển khai [WaitingRoomEstimates.cs](../src/TixFlow.Application/WaitingRoom/WaitingRoomEstimates.cs), trả `estimatedWaitSeconds` từ `/waiting-room/join` và `/waiting-room/status` qua cache 100 ms `WaitingRoomSaleStateCache`, và giữ `previous_position_estimate` trong `sessionStorage` trên frontend.
- **Deterministic Simulation Testing (DST) bước đầu:** Đã triển khai [WaitingRoomDeterministicSimulationTests.cs](../tests/TixFlow.Api.Tests/WaitingRoomDeterministicSimulationTests.cs) và [WaitingRoomFairnessAndEstimatesTests.cs](../tests/TixFlow.Api.Tests/WaitingRoomFairnessAndEstimatesTests.cs), đạt **33/33 test pass** trên build Release (0 fail, 0 skip).

### Cập nhật định hướng xây dựng nhánh Distributed QPID + SWIM + TAG (17/12/2026)
- Thay vì chỉ dừng ở mức kế thừa metric và đối chiếu lý thuyết trên nền Redis tập trung, từ 17/12/2026 TixFlow triển khai song song nhánh **`DistributedQpid`** theo lộ trình 10 phase tại [distributed-waiting-room-roadmap.md](distributed-waiting-room-roadmap.md):
  - Bổ sung **3 bất biến Membership cây khung động** (Koopmans Mục 5.1: bảo toàn cây khung liên thông, tối đa 1 QPID Root, mọi node hội tụ danh sách thành viên) và **tính đúng đắn cộng dồn TAG** (Koopmans Mục 5.2: loại bỏ vòng aggregation cũ theo `iteration` đơn điệu) bên cạnh 5 bất biến nghiệp vụ/tồn kho TixFlow đã chứng minh ở Mục 5.
  - Bổ sung **`DVWR-P8` — Benchmark & Kiểm chứng số liệu tốc độ cao bằng Rust (`zegevlier/waitingroom`)** để tái lập 27.000 lượt DST + Live 3/8/16 node và đối chiếu chéo với TixFlow DVWR, tiếp theo là đối chứng 4 biến thể (`Disabled` vs `RedisFifo` vs `DistributedQpid` tĩnh vs `DistributedQpid + AI Control`) trên cùng bài toán giữ chỗ `oversold = 0` và độ đo $\tau_{\text{e2e}}$.