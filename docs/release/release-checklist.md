# Checklist trước release và bảo vệ

## Đã có bằng chứng

- [x] Regression hiện tại 106/106, TRX lưu trong gói.
- [x] Số liệu phase 9 tính từ JSON; phase 10 smoke/ramp/spike tổng hợp từ raw k6.
- [x] Giữ run soak lỗi và trạng thái campaign failed; không loại lỗi để tuyên bố đạt.
- [x] Bộ setup VPS và fixture migration/restore/restart được kiểm tra ở phase 12.
- [x] Báo cáo, sơ đồ, API, kịch bản và fallback offline có đường dẫn nguồn.
- [x] Rà soát 25/10: verifier có tám test đối chứng âm; số liệu native chart đối chiếu JSON đo; browser fallback được kiểm tra offline.
- [x] Có video bằng chứng dự phòng 42 giây, đã kiểm tra phát lại; không đánh dấu video giao dịch thực tế là đã hoàn thành.
- [x] Đã hoàn tất kiến trúc **Distributed Virtual Waiting Room (`DVWR-P1` → `DVWR-P9`)**: 70/70 DVWR API/cluster tests, 51/51 C# SimTests (290 lượt DST), 27.000 lượt Rust DST + 18 lượt Live Rust vs .NET 8, 4 kịch bản Chaos No-SPOF và 16 lượt k6 đối chứng 4 biến thể (`oversold = 0` trên 20/20 lượt Docker, $\tau_{\text{evict,strict}} = 0{,}000$). Xem [dvwr-live-benchmark.md](../reports/dvwr-live-benchmark.md).
- [x] Đã hoàn tất nghiệm thu cục bộ & đóng gói vận hành **`DVWR-P10` (20–21/12/2026)**: `/internal/metrics` trên từng nút DVWR, `docker-compose.production.yml` cụm 3 nút DVWR + CI build `tixflow-waiting-room-node` + 14 panel Grafana + 17 rule Prometheus (`promtool` pass), `Test-AcceptanceAccounts` (5/5), `Test-AcceptanceAuthAccess` (10/10), `Test-AcceptanceOwnership` (28/28 checks 8 ID), `docker kill` failover sống, **nghiệm thu trình duyệt có đăng nhập 9/9 ca** (`scripts/e2e-authenticated-browser.mjs`: 404 không redirect, OIDC PKCE `S256` + F5, GA DVWR → QR PNG, VIP Reserved `MOCK_DECLINED`→retry, `AUTH-14` cách ly Customer A/B, Organizer `/organizer/waiting-room` + Check-in QR + `409` lặp, Admin Dashboard, `verify.sql = 0`), xuất mới [openapi.json](openapi.json) (**62 paths**), deck 14 slide [TixFlow-defense-dvwr.pptx](TixFlow-defense-dvwr.pptx) và bản thảo Word 6 chương `outputs/Bao-cao-KLTN-TixFlow-DVWR-20261221.docx`. Xem [dvwr-phase10-acceptance-evidence-20261220.md](../reports/dvwr-phase10-acceptance-evidence-20261220.md) và [dvwr-browser-e2e-evidence-20261221.md](../reports/dvwr-browser-e2e-evidence-20261221.md).

- [x] Đã hoàn tất đánh giá **AI Booking Assistant với OpenAI Provider thật (`G2` — 21/12/2026)**: `gpt-5.4-mini`, `20/20` ca hoàn tất (`0` lỗi/fallback), chọn tool `11/11` (`100%`), chấm tay ngữ nghĩa `18/20` (`90,0%`, `0` ảo giác), phòng thủ an toàn `7/7` (`100%`), độ trễ `p50 = 2.265 ms` / `p95 = 2.718 ms`, chặn dùng token người khác `403 ASSISTANT_OWNER_MISMATCH` và replay idempotent `confirm-hold`. Xem [phase11-ai-live-evaluation-20261221.md](../reports/phase11-ai-live-evaluation-20261221.md).

## Chưa đủ điều kiện đóng release

| Gate | Điều kiện đóng | Bằng chứng cần lưu |
|---|---|---|
| G1 — Soak và độ trễ *(DONE)* | Đã đóng bằng chứng Soak Active 30 phút đạt (03/12) và chiến dịch 20 lượt Docker `DVWR-P9` (`oversold = 0`, Hold p50 giảm 50–58×, Fast-Path giảm 133×); giữ lịch sử run soak 22/10 lỗi để minh bạch | [waiting-room-phase09-scale-20261203.md](../reports/waiting-room-phase09-scale-20261203.md), [dvwr-live-benchmark.md](../reports/dvwr-live-benchmark.md) |
| G2 — AI thực tế *(DONE 21/12)* | Đã chạy 20 case + 2 hội thoại nhiều lượt trên `OpenAI / gpt-5.4-mini` (chấm tay `18/20`, tool `11/11`, safety `7/7`, `0` fallback, `p50=2.265 ms`, `403 ASSISTANT_OWNER_MISMATCH` cross-user); ghi nhận thêm chi phí billing từ OpenAI Dashboard | [phase11-ai-live-evaluation-20261221.md](../reports/phase11-ai-live-evaluation-20261221.md) |
| G3 — VPS *(chờ VPS/DNS/SSH)* | Người dùng điền SSH/domain/registry (`api`, `worker`, `waiting-room-node`, `frontend`); HTTPS, login, hold/payment/expiry/ticket, restart/redeploy đạt | checklist ngày giờ, logs được lọc secret, image digest, browser evidence |
| G4 — Phục hồi *(chờ VPS)* | Restore DB + QR/assistant keys trên stack cách ly; login và đọc vé cũ đạt | thời gian toàn quy trình, tuổi backup, smoke; không gọi fixture 1,281 s là RTO |
| G5 — Bản phát hành | Đã xuất mới `openapi.json` (62 paths) và kiểm chứng local; còn chốt commit sạch hai repo, chạy CI publish 4 image digest và đóng gói ZIP bàn giao cuối | cặp SHA backend/frontend, digest API/Worker/WaitingRoom.Node/frontend, migration checksums |
| G6 — Bàn giao *(chờ quay video)* | Người khác chạy trên máy sạch; quay walkthrough 8–12 phút và video ứng dụng thật (gồm demo kill nút DVWR sống) | OS/runtime, lệnh, kết quả, video có ngày/version; che thông tin nhạy cảm |
| G7 — Hồ sơ trường *(chờ điền bìa mẫu Word)* | Đã đồng bộ báo cáo 6 chương, xuất sẵn bản thảo Word `outputs/Bao-cao-KLTN-TixFlow-DVWR-20261221.docx`, dựng deck 14 slide [TixFlow-defense-dvwr.pptx](TixFlow-defense-dvwr.pptx), sơ đồ, API guide, tổng quan học thuật, đặc tả hình thức & 12 tài liệu tham khảo (21/12); còn điền thông tin sinh viên/giảng viên theo mẫu Word trường | [thesis-report.md](thesis-report.md), [TixFlow-defense-dvwr.pptx](TixFlow-defense-dvwr.pptx), [dvwr-browser-e2e-evidence-20261221.md](../reports/dvwr-browser-e2e-evidence-20261221.md) |

Chỉ đánh dấu gate khi có đường dẫn evidence, ngày thực hiện và người kiểm tra. G3/G4 được hoãn theo yêu cầu chỉ setup VPS; không coi thời gian chờ hoặc đã có script là nghiệm thu đạt. Không tự commit/tag các thay đổi hiện tại trong quá trình đóng gói review.
