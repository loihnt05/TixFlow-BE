# Demo 10 phút và phương án dự phòng

Đây là kịch bản diễn tập, chưa phải biên bản đã chạy browser/VPS. Dùng dữ liệu demo riêng; không trình chiếu `.env`, token, secret, QR còn giá trị sử dụng hoặc tài khoản thật.

## Chuẩn bị trước buổi demo

Khởi động backend/Worker/Keycloak/frontend theo README, chạy smoke, kiểm tra event đang mở bán và suất diễn còn tương lai. Chuẩn bị Customer cùng Organizer sở hữu event bằng hai browser profile để không nhầm role. Chọn loại vé còn đủ số lượng và một ghế để chứng minh xung đột. Không sửa ngày giờ hệ điều hành để ép seed còn hạn.

Mở sẵn catalog, account, Organizer check-in, report/biểu đồ và `offline-demo.html`. Với Assistant, nếu không có provider key thì giới thiệu fallback đúng phạm vi; không nhập câu rồi diễn như model thật đã trả lời. Với expiry mặc định 10 phút, chuẩn bị một hold sắp hết hạn trước giờ trình bày; nếu thay TTL cho demo, ghi cấu hình rõ và khởi động lại trước buổi demo, không sửa giữa bài.

## Lịch trình

| Thời gian | Thao tác/lời dẫn | Kết quả cần quan sát |
|---|---|---|
| 0:00–0:45 | Giới thiệu bài toán Flash Sale, oversell và kiến trúc DVWR không SPOF (QPID + SWIM + TAG + AI Control) | Phạm vi payment mock, kết quả local và 3 gate ngoài hạ tầng được nêu rõ |
| 0:45–1:30 | Đăng nhập Customer (Keycloak OIDC PKCE `S256`), xem catalog & sự kiện bật DVWR | Role đúng, catalog đọc API, không lộ token |
| 1:30–3:15 | Tham gia phòng chờ DVWR (`docker-compose.dvwr.local.yml` 3 nút) → **trình diễn `docker kill` trực tiếp 1 nút DVWR** khi đang xếp hàng → xem client tự chuyển nút (`requeuedOnFailover=true`) và nhận `Pass` vào tạo Hold | Giữ nguyên thứ tự chờ, không rớt phiên, Hold Gate chặn truy cập không có Pass (`409`) |
| 3:15–4:45 | Checkout, payment mock thành công, chờ Worker phát vé QR ở `/account/tickets` | Một order, trạng thái Paid; QR PNG ký mật mã đến bất đồng bộ |
| 4:45–5:45 | Organizer check-in vé demo, quét lại lần hai và xem Orders/Attendees/Analytics | Lần hai bị chặn `409 TICKET_ALREADY_USED`; role/ownership (28/28 checks) đúng |
| 5:45–6:45 | Hủy hold hoặc minh họa tranh ghế cố định (Reserved Seating `409`) | Tồn được hoàn một lần; không cho 2 khách giữ cùng 1 ghế |
| 6:45–7:45 | Assistant tìm kiếm và xác nhận nếu có `OPENAI_API_KEY`; nếu không, trình bày fallback an toàn | Proposal chưa giữ tồn; confirm mới gọi Booking qua Hold Gate |
| 7:45–9:30 | Đối chiếu kết quả thực nghiệm: 27.000 lượt Rust DST + 290 lượt C# DST ($\tau \le 0{,}005$), Chaos kill Root/Redis, 4 biến thể k6 (Hold p50 giảm 50–58×, Fast-Path giảm 133× chờ lúc thấp tải) | Mọi số liệu truy vết trực tiếp về CSV/SHA-256 trong `docs/reports/` |
| 9:30–10:30 | Trình bày Grafana 14 panel (QPID/SWIM/TAG/AI), `docker-compose.production.yml` và 3 gate ngoài hạ tầng còn mở | Trung thực: không tuyên bố VPS thật hay Live OpenAI đã chạy |

## Nếu gặp lỗi

| Tình huống | Xử lý trên sân khấu | Điều không được suy diễn |
|---|---|---|
| Mất Internet | Stack local đã có image vẫn có thể chạy; nếu auth/provider cần mạng, chuyển offline-demo | Walkthrough evidence không chứng minh phiên UI vừa thành công |
| OpenAI timeout/quota | Chỉ rõ fallback, quay catalog và tiếp tục luồng đặt vé thủ công | Không giả kết quả AI hoặc dùng test transport để nói model đạt accuracy |
| Worker/queue trễ | Chờ/poll trạng thái đơn; giải thích outbox; chuyển sơ đồ nếu hết thời gian | Paid không đồng nghĩa ticket đã sẵn sàng ngay |
| 409 hết vé/quote đổi | Chọn lại theo dữ liệu mới; trình bày đây là xung đột được xử lý | Không bỏ qua kiểm tra để ép demo thành công |
| Stack lỗi | Mở fallback offline và chỉ nguồn raw/manifest | Không reset/delete volume trong buổi bảo vệ |

## Video cần quay sau nghiệm thu UI

Quay bản 8–12 phút theo lịch trên, hiển thị version/ngày ở đầu; che password/JWT và dữ liệu cá nhân. Ghi rõ môi trường local hay VPS, cấu hình AI enabled/fallback và payment mock. Xem lại toàn bộ video, xác nhận âm thanh/chữ đủ đọc, lưu SHA-256 cùng snapshot source tương ứng. Hiện chưa có video thao tác thực tế trong bộ evidence.

Đã có [video bằng chứng dự phòng](TixFlow-evidence-fallback.webm) khoảng 42 giây, không âm thanh, dựng từ bảy trang offline đã kiểm tra. Nhãn xuyên suốt video nói rõ đây là walkthrough evidence, không phải giao dịch ứng dụng/VPS. [Provenance](fallback-video.json) ghi hash video, hash HTML và ảnh nguồn; có thể dùng cùng thuyết minh trực tiếp khi stack không sẵn sàng.

## Câu hỏi dự kiến

- **Vì sao dùng PostgreSQL để chống oversell?** Conditional update, transaction và constraint kiểm tra cùng nguồn dữ liệu; cache không quyết định inventory.
- **Message gửi lặp có tạo thêm vé?** Inbox và uniqueness theo OrderItem/ordinal bảo vệ hiệu ứng; ACK sau commit. Không gọi delivery là exactly-once.
- **Tối ưu nhanh hơn bao nhiêu?** Trả lời theo từng workload và số lần lặp; đưa cả p95/p99 xấu đi trong HTTP, không dùng số TestServer làm SLA.
- **AI có tự thanh toán không?** Không có tool đó; giữ vé cũng cần confirmation rồi Booking kiểm tra lại.
- **Đã sẵn sàng production chưa?** Setup đã có; nghiệm thu VPS/restore/browser và các gate release vẫn mở.

### Câu hỏi dự kiến bổ sung về Distributed Virtual Waiting Room & Học thuật (20/12/2026)

- **Tính công bằng của Waiting Room được đo và chứng minh như thế nào?** Sử dụng khoảng cách **Kendall-Tau chuẩn hóa** ($\tau$) theo Koopmans (2024) và Kendall (1938). Qua 290 lượt C# DST (`TixFlow.WaitingRoom.SimTests`) đạt $\tau \in [0{,}000,\; 1{,}374\times 10^{-3}]$, 27.000 lượt Rust DST khớp Bảng 6.1 Koopmans với $|\Delta\tau|_{\max} = 7{,}08\times 10^{-6}$, và trên 18 lượt Live + 12 lượt Flash Sale k6 đạt $\tau_{\text{evict,strict}} = 0{,}000 \le 0{,}005$.
- **TixFlow DVWR cải tiến gì so với Koopmans (2024) và Cloudflare/AWS?** Giải quyết hai điểm yếu lớn ở Chương 9 Koopmans: (1) dùng **histogram `join_time` qua TAG** để ước lượng vị trí/ETA chính xác, và (2) dùng **AI điều tiết hai chiều + Fast-Path User Slots** giảm **133×** độ trễ chờ lúc thấp tải (`1.728 ms → 13 ms`, 100% đi thẳng) đồng thời chủ động thu hồi fast-path và siết `desired_user_count` khi đột biến (`Hold p50` giảm **50,6×–57,9×**), gắn chặt PostgreSQL ACID (`oversold = 0`).
- **Nếu QPID Root hoặc Redis sập giữa đợt mở bán thì sao?** Trong diễn tập Chaos sống (`dvwr-live-benchmark.md`): giết QPID Root (`dvwr-node-1`) trên 5 node → SWIM phát hiện sau `4,58 s`, bầu Root mới `dvwr-node-4` sau `15,40 s`, hoàn tất `400/400` admitted và `50/50` holds; giết Redis → nhánh baseline `RedisFifo` chết 100% (`503`), còn `DistributedQpid` vẫn chạy hoàn chỉnh `1.000/1.000` joins & `50/50` holds (`oversold = 0`).