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
### 2.3. Koopmans (2024) — Distributed Virtual Waiting Room trên QPID + SWIM + TAG

Luận văn của Josja Koopmans (Radboud University, 2024) [1] thiết kế và cài đặt bằng Rust một phòng chờ ảo phân tán mã nguồn mở **ưu tiên tính công bằng (FIFO) và không có điểm lỗi đơn (No-SPOF)**:
- **Lõi hàng đợi ưu tiên phân tán — QPID** (Bajpai, Dhara, & Krishnaswamy, 2008 [4]): Mỗi nút duy trì hàng đợi ưu tiên cục bộ (*item locality* — phần tử không di chuyển giữa các nút) và liên kết các nút qua một **cây khung có gốc (*rooted spanning tree*)** với bảng trọng số (*weight table*) cập nhật lười (*lazy updating*). Trọng số mỗi người dùng là bộ ba `(join_time, ticket_id, node_id)`.
- **Mở rộng QPID cho môi trường thực:**
  - Loại bỏ thông điệp trả về không cần thiết của `deleteMin` để giảm lưu lượng mạng.
  - Gắn bộ đếm theo cặp nút để vận hành trên kênh mạng **không đảm bảo FIFO** (*non-FIFO channel workaround*).
  - **Phát hiện lỗi bằng SWIM rút gọn** (Das, Gupta, & Motivala, 2002 [5]) sử dụng lựa chọn mục tiêu thăm dò kiểu *Round-Robin* (bỏ cơ chế *suspicion* và *infection dissemination* để phát hiện nhanh hơn trong điều kiện không có phân mảnh mạng).
  - **Thay đổi thành viên động (*dynamic membership changes*):** Thêm/xóa nút và nối lại các thành phần liên thông của cây khung theo số phiên bản (*spanning tree iteration number*); khi xảy ra xung đột đồng thời, tái tạo cây khung xác định theo thứ tự ID nút.
  - **Tổng hợp số lượng và xả hàng bằng TAG** (Madden et al., 2002 [8]): Nút gốc QPID kích hoạt định kỳ phép cộng dồn dạng cây để thu tổng số người đang ở trên site và trong hàng, từ đó tính số lượng cần `deleteMin`.
- **Kết quả thực nghiệm của Koopmans (2024):**
  - *Deterministic Simulation Testing* (lấy cảm hứng từ FoundationDB — Wilson, 2014 [12]): trên 27 tổ hợp (100/500/2.500 người dùng; 0/1/5 nút thêm/xóa; lặp 1.000 lần), khoảng cách Kendall-Tau chuẩn hóa [6] đạt $\tau \in [3{,}01\times 10^{-5},\; 8{,}43\times 10^{-4}]$, thấp hơn nhiều ngưỡng mục tiêu $\tau \le 0{,}005$.
  - *Live Environment Testing* (5.000 người dùng, tối đa 500 đồng thời, 1 máy chủ 2 vCPU / 8 GB RAM): thông lượng trung bình đạt **36,3 users/s** (3 nút), **33,4 users/s** (8 nút) và **23,4 users/s** (16 nút).
- **Hạn chế được chính tác giả chỉ ra (Chương 9 [1]):**
  - Giả định không có phân mảnh mạng (*no network partitions*) và đồng hồ đồng bộ tuyệt đối giữa các nút.
  - Mọi nút đều phải biết toàn bộ danh sách thành viên; tăng số nút làm tăng số bước nhảy (*hops*) của `deleteMin` nên giảm thông lượng.
  - Ước lượng vị trí sơ khai (`vị trí cục bộ × số nút`) sai lệch lớn khi gần đầu hàng; chưa có ước lượng thời gian chờ (*ETA*).
  - Luôn đưa mọi người dùng vào hàng chờ kể cả khi tải thấp (*chưa có dynamic activation*).
  - Tách biệt với nghiệp vụ tồn kho/giữ chỗ và chưa có điều tiết thích ứng theo sức khỏe DB/API phía sau.
---

## 3. Phân tích Các Hàng đợi Ưu tiên Phân tán Liên quan

Bên cạnh QPID [4], ba hướng thiết kế hàng đợi ưu tiên phân tán nổi bật trong tài liệu học thuật và công nghiệp là:

1. **FOQS — Scaling a Distributed Priority Queue (Meta, Nanavati & Joshi, 2021 [9]):** Lưu trữ và sắp xếp phần tử bằng cụm cơ sở dữ liệu phân tán (MySQL) để các nút ứng dụng hoàn toàn *stateless*, dễ hỗ trợ các thao tác phụ trợ như đếm tổng phần tử hoặc xóa phần tử giữa hàng. Tuy nhiên, FOQS đẩy toàn bộ bài toán dự phòng và sắp xếp nghiêm ngặt xuống tầng DB và tăng độ phức tạp vận hành lưu trữ bền vững.
2. **SprayList (Alistarh et al., 2015 [2]):** Cấu trúc hàng đợi ưu tiên nới lỏng (*relaxed priority queue*) có khả năng mở rộng cao cho môi trường đa luồng/phân tán bằng cách chấp nhận lấy phần tử trong vùng cận đỉnh thay vì đúng phần tử nhỏ nhất tuyệt đối, đổi công bằng chặt lấy thông lượng.
3. **A Scalable Relaxed Distributed Priority Queue (Lin & Liang, 2020 [7]):** Xây dựng trên các hàng đợi cục bộ tương tự QPID nhưng khi xả hàng chỉ lấy mẫu ngẫu nhiên một số nút rồi chọn phần tử ưu tiên nhất trong tập mẫu. Cách này giúp thêm/xóa nút rất đơn giản nhưng tính công bằng suy giảm mạnh khi số nút tăng (người dùng thiếu may mắn có thể bị kẹt rất lâu phía sau vị trí công bằng của mình) [1].
---

## 4. Bảng So sánh Đa chiều: TixFlow và Các Giải pháp Hiện có

| Tiêu chí so sánh | Cloudflare Waiting Room [10][11] | AWS Virtual Waiting Room [3] | Koopmans (2024) — QPID DVWR [1] | FOQS (Meta) [9] | **TixFlow (Đề tài này)** |
|---|---|---|---|---|---|
| **Kiến trúc & Lưu trữ hàng đợi** | Workers + Durable Objects tại mạng biên (bucket 1 phút) | DynamoDB + ElastiCache Redis (managed cloud) | Thuần in-memory phân tán trên cây khung QPID + SWIM + TAG (Rust) | Stateless app + cụm MySQL phân tán | **Modular Monolith (.NET 8 đa replica) + Redis 7.4 Lua dùng chung + PostgreSQL 16 ACID** |
| **Tính công bằng (Fairness / $\tau$)** | Thấp trong cùng bucket 1 phút (ngẫu nhiên khi xả một phần bucket) | Cao theo ID tự tăng toàn cục | Rất cao (Relaxed FIFO): thực đo $\tau \in [3{,}0\times 10^{-5},\, 8{,}4\times 10^{-4}]$ | Cao (sắp xếp tại DB) | **Strict FIFO tại tầng Redis (`INCR` + Sorted Set Lua, $\tau_{\text{server}} = 0$)**; reconnect giữ nguyên vị trí theo `subject` |
| **Thông lượng & Khả năng mở rộng** | Cực cao (quy mô Internet) | Cao (phụ thuộc hạn mức DynamoDB/Redis & chi phí) | Trung bình (36,3 → 23,4 users/s khi tăng 3 → 16 nút do hop `deleteMin`) | Rất cao ở quy mô doanh nghiệp lớn | Đã đo local 3 API replica: 5.000 join `200`, 1.000 admission, Soak 30 phút đạt; đang xử lý tail latency (join/status p95) trước khi đóng Phase 09 |
| **Kiểm soát sức chứa phiên hoạt động (`ActiveUsers <= C`)** | Có (theo `Pass` trên site) | Có (qua counter & token) | Có (tổng hợp số `Pass` bằng TAG định kỳ, có thể hơi vượt nhẹ) | Không chuyên biệt cho waiting room | **Chặt chẽ theo từng suất diễn (`wr:active:{sessionId}`):** giữ slot xuyên suốt `Admitted → Bound → Active → Completed/Expired`, đối soát lại từ DB sau restart |
| **Gắn kết giao dịch tồn kho ACID (`oversold = 0`)** | Không (tách rời website) | Không (tách rời website) | Không (website-agnostic) | Không (chỉ là queue service) | **Gắn kết chặt 2 lớp:** Admission Token ràng buộc 1-1 với `Idempotency-Key + payloadHash`; PostgreSQL khóa thứ tự + conditional update + partial unique index bảo chứng `oversold = 0` |
| **Hành vi khi lỗi & Điểm lỗi đơn (SPOF)** | Phụ thuộc cloud Cloudflare | Phụ thuộc DynamoDB / ElastiCache | Không SPOF (khi còn $\ge 1$ nút sống, giả định không phân mảnh mạng) | Dựa vào HA của MySQL | **Fail-closed tại Hold Gate** (`503` khi Redis lỗi); API/Worker stateless không SPOF; Redis là điểm điều phối dùng chung (cần HA/Sentinel & diễn tập failover khi lên production) |
| **Điều tiết động (Adaptive / AI Predictive)** | Kích hoạt động khi vượt tải [11] | Thủ công / cấu hình ngoài | Tham số mục tiêu tĩnh (đề xuất làm động ở tương lai) | Không | **Adaptive Admission (Phase 08)** theo Hold p95, 429/5xx, DB probe, Worker/outbox + hysteresis; **AI Predictive Admission (Phase 09A)** dạng Shadow/Advisory/BoundedAuto (cap 20%, mặc định tắt) |
| **Chống lạm dụng & Vượt cổng** | Tích hợp WAF/Bot Management của Cloudflare | Token ký + API Gateway | `Ticket`/`Pass` ký mật mã | Không chuyên biệt | JWT OIDC (`sub` matching), Data Protection token, quota Redis theo subject/IP, **Cloudflare Turnstile tùy chọn**, Hold Gate bắt buộc ở API |
| **Ước lượng vị trí trong hàng** | Theo bucket / ETA | Truy vấn DB các ID nhỏ hơn | `local_pos × N` (lệch khi gần đầu hàng) | Truy vấn DB | Chính xác theo `ZRANK` trong Sorted Set Redis (chưa bổ sung ETA động) |
| **Độc lập hạ tầng (Self-hostable)** | Không (SaaS độc quyền) | Không (khóa vào AWS) | Có (tự vận hành bằng Docker/VM) | Phức tạp (cần hạ tầng DB lớn) | **Có (Docker Compose + Nginx + PostgreSQL + Redis + RabbitMQ + Keycloak, triển khai được trên VPS tự quản trị)** |
### Nhận xét tổng hợp vị trí đóng góp của TixFlow
So với các hệ thống trên, **TixFlow không cạnh tranh về thông lượng biên toàn cầu với Cloudflare** và **không thay thế bài toán hàng đợi phân tán thuần không-SPOF trên cây khung QPID như Koopmans (2024)**. Thay vào đó, TixFlow giải quyết một **khoảng trống thực tiễn rất rõ ràng của hệ thống bán vé tự chủ hạ tầng (*self-hosted ticketing*)**:
1. Kết hợp **hàng chờ FIFO nghiêm ngặt bằng Redis Lua** với **vòng đời phiên mua vé gắn chặt Hold/Checkout/Payment trên PostgreSQL** (`Admitted → Bound → Active → Completed/Expired`) để đảm bảo cả *fairness* lẫn *zero overselling*;
2. Tích hợp **điều tiết thích ứng có trễ (*hysteresis*) theo sức khỏe thực tế của DB/API/Worker** và đặt nền móng cho **dự báo tải có biên an toàn (`BoundedAuto`)** — điều mà cả Cloudflare (thuần ngưỡng lưu lượng) lẫn Koopmans (tham số tĩnh) chưa gắn trực tiếp vào tín hiệu giao dịch DB/Outbox;
3. Có thể đóng gói và triển khai trọn bộ trên hạ tầng VPS độc lập không phụ thuộc nhà cung cấp đám mây độc quyền.
---

## 5. Bài học Thiết kế & Hướng Phát triển Tiếp thu từ Koopmans (2024)

Đối chiếu với Chương 6 và Chương 9 của Koopmans (2024) [1], bốn hướng hoàn thiện học thuật và kỹ thuật có giá trị cao nhất cho TixFlow gồm:
1. **Lượng hóa công bằng bằng Kendall-Tau ($\tau$) trên tải thực tế:** Bổ sung bộ tính $\tau$ vào script hậu xử lý k6 để báo cáo song hành giữa độ trễ, thông lượng và độ lệch công bằng end-to-end.
2. **Kiểm thử mô phỏng xác định (*Deterministic Simulation Testing* — [12]):** Xây dựng harness mô phỏng xác định cho bộ điều khiển Adaptive/Predictive để kiểm tra hàng nghìn tổ hợp lỗi trễ mạng, biến động tải và suy giảm DB có khả năng tái lập chính xác theo seed.
3. **Kích hoạt hàng chờ động khi tải thấp (Koopmans Mục 9.2; Thomas 2023 [11]):** Hỗ trợ cơ chế *fast-path slots* để không ép người dùng vào phòng chờ khi lưu lượng dưới ngưỡng an toàn, tự động chuyển sang chế độ xếp hàng khi phát hiện đột biến.
4. **Ước lượng thời gian chờ (*ETA*) và vị trí đơn điệu (Koopmans Mục 9.1 & Phụ lục A.1.1):** Kế thừa nguyên tắc `previous_position_estimate` (không để vị trí hiển thị nhảy ngược lên gây tâm lý tiêu cực cho người chờ) và kết hợp tốc độ xả thực tế để cung cấp ETA đáng tin cậy.
---

## 6. Danh mục Tài liệu Tham khảo Học thuật (Bibliography)

### A. Tài liệu học thuật và công trình liên quan

- **[1]** Josja Koopmans. *"Distributed Virtual Waiting Room"*. Bachelor's Thesis in Computing Science, Radboud University, July 28, 2024. Supervisors: prof. dr. ir. A.P. de Vries, dr. J.C. Rot; Assessor: dr. J.S.L. Junges. Implementation: https://github.com/zegevlier/waitingroom.
- **[2]** Dan Alistarh, Justin Kopinsky, Jerry Li, and Nir Shavit. *"The SprayList: A Scalable Relaxed Priority Queue"*. In: *ACM SIGPLAN Notices*, Vol. 50, No. 8 (Dec. 2015), pp. 11–20. ISSN: 0362-1340, 1558-1160. DOI: `10.1145/2858788.2688523`. URL: https://dl.acm.org/doi/10.1145/2858788.2688523.
- **[3]** Amazon AWS. *Virtual Waiting Room on AWS*. AWS Solutions Implementation. URL: https://aws.amazon.com/solutions/implementations/virtual-waiting-room-on-aws/ (Repository: https://github.com/aws-solutions/virtual-waiting-room-on-aws).
- **[4]** Ratan Bajpai, Krishna Kishore Dhara, and Venkatesh Krishnaswamy. *"QPID: A Distributed Priority Queue with Item Locality"*. In: *IEEE International Symposium on Parallel and Distributed Processing with Applications (ISPA 2008)*, Sydney, NSW, Australia, Dec. 10–12, 2008, IEEE Computer Society, pp. 215–223. DOI: `10.1109/ISPA.2008.90`. URL: https://doi.org/10.1109/ISPA.2008.90.
- **[5]** Abhinandan Das, Indranil Gupta, and Ashish Motivala. *"SWIM: Scalable Weakly-consistent Infection-style Process Group Membership Protocol"*. In: *Proceedings of the 2002 International Conference on Dependable Systems and Networks (DSN 2002)*, Bethesda, MD, USA, June 23–26, 2002, IEEE Computer Society, pp. 303–312. DOI: `10.1109/DSN.2002.1028914`. URL: https://doi.org/10.1109/DSN.2002.1028914.
- **[6]** M. G. Kendall. *"A New Measure of Rank Correlation"*. In: *Biometrika*, Vol. 30, No. 1/2 (1938), pp. 81–93. ISSN: 0006-3444. DOI: `10.2307/2332226`. URL: http://www.jstor.org/stable/2332226.- **[7]** Bill S. Lin and Xiaohua Victor Liang. *"A Scalable Relaxed Distributed Priority Queue"*. Stanford University CS244B Project Report, Spring 2020. URL: http://www.scs.stanford.edu/20sp-cs244b/projects/Distributed%20Priority%20Queue.pdf.
- **[8]** Samuel Madden, Michael J. Franklin, Joseph M. Hellerstein, and Wei Hong. *"TAG: A Tiny AGgregation Service for Ad-Hoc Sensor Networks"*. In: *5th Symposium on Operating Systems Design and Implementation (OSDI 2002)*, Boston, MA, USA, Dec. 9–11, 2002, USENIX Association. DOI: `10.1145/844128.844142`. URL: http://www.usenix.org/events/osdi02/tech/madden.html.
- **[9]** Akshay Nanavati and Girish Joshi. *"FOQS: Scaling a Distributed Priority Queue"*. Engineering at Meta, Feb. 22, 2021. URL: https://engineering.fb.com/2021/02/22/production-engineering/foqs-scaling-a-distributed-priority-queue/.
- **[10]** Fabienne Semeria, George Thomas, and Mathew Jacob. *"Building Waiting Room on Workers and Durable Objects"*. The Cloudflare Blog, June 16, 2021. URL: https://blog.cloudflare.com/building-waiting-room-on-workers-and-durable-objects.
- **[11]** George Thomas. *"How Waiting Room Makes Queueing Decisions on Cloudflare's Highly Distributed Network"*. The Cloudflare Blog, Sept. 20, 2023. URL: https://blog.cloudflare.com/how-waiting-room-queues.
- **[12]** Will Wilson. *"Testing Distributed Systems w/ Deterministic Simulation"*. Strange Loop / FoundationDB Talk, Sept. 2014. URL: https://www.youtube.com/watch?v=4fFDFbi3toc.
### B. Tài liệu kỹ thuật và bằng chứng nội bộ của dự án TixFlow
*(Phân tách riêng khỏi tài liệu tham khảo học thuật để đảm bảo quy chuẩn trích dẫn)*

- Đặc tả hình thức & phân tích tính đúng đắn Waiting Room: [virtual-waiting-room-formal-spec-and-analysis.md](virtual-waiting-room-formal-spec-and-analysis.md)
- Hiện trạng kỹ thuật Waiting Room: [virtual-waiting-room-tixflow.md](virtual-waiting-room-tixflow.md)
- Báo cáo Phase 07 (Active Session) & Phase 08 (Adaptive Admission): [phase-7-waiting-room-active-session.md](phase-7-waiting-room-active-session.md), [phase-8-adaptive-admission.md](phase-8-adaptive-admission.md)
- Báo cáo đo tải Phase 09 & Chẩn đoán: [waiting-room-phase09-scale-20261203.md](reports/waiting-room-phase09-scale-20261203.md), [waiting-room-phase09-diagnostics-20261205.md](reports/waiting-room-phase09-diagnostics-20261205.md)
- Đặc tả AI dự báo tải (Phase 09A): [ai-predictive-admission-spec.md](ai-predictive-admission-spec.md)
- Nghiệm thu API local 05/12/2026: [acceptance-local-20261205.md](reports/acceptance-local-20261205.md)
- Lộ trình 12 phase còn lại: [remaining-work-phases-20261127.md](remaining-work-phases-20261127.md)