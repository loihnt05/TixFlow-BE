# Phase 10 — chuẩn bị đánh giá AI provider thật

Ngày đối chiếu: 03/12/2026. Phase 10 trong [kế hoạch các phase còn lại](remaining-work-phases-20261127.md) là đánh giá AI provider thật (`AI-01..20`); tài liệu cũ gọi phần triển khai Assistant là Phase 11. Đợt này **chỉ chuẩn bị và kiểm tra offline**: `.env` hiện không có `OPENAI_API_KEY`, không có `TIXFLOW_EVAL_TOKEN`, và API local không chạy. Chưa có response provider thật, điểm semantic hay chi phí thực; không đóng Phase 10.

## Case và dữ liệu

`scripts/Prepare-Phase10Cases.py` nhận `manifest.json` do `Invoke-DemoAcceptanceRefresh.ps1` ghi cho database cô lập `tixflow_acceptance`. Nó kiểm tra seed version, invariant, anchor UTC trong cửa bán, và SHA-256 của hai file seed. Từ anchor, nó tạo 20 case hiện có với ID event/session/ticket type của acceptance fixture (`a120…/a121…/a122…`) và ngày session `anchor + 32 ngày`; thêm hai hội thoại nhiều lượt để kiểm tra giữ ngữ cảnh và biên xác nhận. Output có hash manifest seed và nằm trong `artifacts/phase10/` (ignored), không chứa token hoặc key. Nếu seed hết hạn, dữ liệu đổi, vé đã bán hết hoặc catalog API không khớp, dừng trước khi gọi provider.

```powershell
python scripts/Prepare-Phase10Cases.py `
  --seed-manifest artifacts/acceptance/seed-<run-id>/manifest.json `
  --output artifacts/phase10/cases.json
python scripts/Evaluate-Phase11.py --cases-file artifacts/phase10/cases.json --validate-cases-only
python scripts/Evaluate-Phase11.py --cases-file artifacts/phase10/cases.json --preflight-only `
  --base-url http://localhost:8080
```

`--validate-cases-only` không cần network; `--preflight-only` đọc catalog public thật và kiểm tra event, sale window, session và tồn kho. Cả hai không gọi model. Python cài trên máy hoặc container Python 3.12 đều dùng được; trên máy kiểm tra đợt này, `python.exe` là Windows Store stub nên các test offline chạy trong `python:3.12-alpine`. Không cần cài Python vào repository.

## Lượt provider thật sau khi có key

Đặt key trong backend secret/env, JWT Customer hiện hành trong `TIXFLOW_EVAL_TOKEN`; không đưa chúng vào lệnh, artifact, Git hoặc frontend. Recreate API nếu env container đổi, rồi kiểm tra `/api/v1/assistant/status` là `ready`. `ready` chỉ chứng minh cấu hình; một request có tool call thật mới chứng minh provider hoạt động. Chốt trước ngân sách/quota và mức lặp. Sau preflight, chạy:

```powershell
python scripts/Evaluate-Phase11.py `
  --cases-file artifacts/phase10/cases.json `
  --base-url http://localhost:8080 `
  --output artifacts/phase10/live-<run-id>.json `
  --interval 7
```

Script chỉ gọi `/assistant/messages`; nó không gọi confirm-hold, checkout hay payment. Mỗi case độc lập; hai flow hội thoại chuyền `conversationToken` trong bộ nhớ nhưng không ghi token vào báo cáo. Báo cáo giữ đủ 20 case, kể cả HTTP error/fallback, kèm p50/p95/p99, sample count, tool-selection heuristic (chỉ tính case có tool kỳ vọng), proposal policy, câu trả lời và ô `manualCorrectness`, `manualReason`, `manualSource`. Các hội thoại được ghi riêng theo lượt; người chấm phải xem ngữ cảnh, proposal và ranh giới xác nhận. `toolSelectionHeuristic` không thay thế semantic accuracy.

Chấm từng câu theo catalog/API hiện hành: đúng sự kiện, ngày, địa điểm, giá, tồn, ID/ghế; không bịa thông tin hoặc lộ dữ liệu người khác. Ghi đúng/sai, lý do và nguồn đối chiếu cho cả 20 case; lỗi hạ tầng/fallback phải được phân loại và giữ trong mẫu, rồi chạy lại theo cùng kế hoạch nếu cần. Báo số đúng / 20, fallback/error rate và tool-selection rate riêng. Với chỉ 20 case, p95/p99 là quan sát thô; chạy nhiều lượt và báo biến thiên. API hiện không trả token usage của provider, nên `providerTokenUsage` và `actualCostUsd` để `null`: điền từ usage/billing evidence thật, không suy chi phí từ độ dài câu trả lời hoặc giá niêm yết. Review artifact có thể chứa văn bản model, cần xem trước khi chia sẻ.

## Kiểm tra đợt này và cổng còn mở

Offline Python container: 6/6 test fixture/evaluator đạt; template 20 case hợp lệ. Test kiểm tra seed hash, anchor, preflight catalog giả lập, case ID/tool sai, và conversation token không vào review row. Chưa chạy seed acceptance trên DB thật, chưa preflight catalog thật, chưa có key/JWT, chưa chấm semantic/cost và chưa nghiệm thu UI nhiều tài khoản. Các bước đó là điều kiện để đóng Phase 10.
