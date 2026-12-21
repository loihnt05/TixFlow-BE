# Báo cáo Minh chứng Kiểm thử Cải tiến Production Ch. 9 & Điều tiết Lưu lượng AI Cao/Thấp (`DVWR-P7`)

- **Ngày kiểm chứng:** 19/12/2026
- **Phạm vi triển khai:**
  - **`7A — Ước lượng vị trí & ETA động qua TAG (Koopmans Mục 9.1):`** Xây dựng `JoinTimeHistogram` (kết hợp mẫu đầu chính xác `HeadJoinTimesMs` 16 phần tử + 16 bucket khoảng thời gian bảo toàn tổng chính xác khi gộp cây khung), bổ sung `TagDisseminationMessage` & `TagClusterSnapshot` phát tán histogram và tốc độ xả trung bình trượt EMA (`ObservedEvictionRatePerSecond`) từ QPID Root xuống mọi node; giữ hiển thị vị trí đơn điệu không lùi (`WaitingRoomTicket.WithRefresh`) và tính `EstimatedWaitSeconds` động.
  - **`7B — Fast-path User Slots khi tải thấp (Koopmans Mục 9.2):`** Bổ sung `WaitingRoomPass.CreateFastPath`, phân bổ deterministic slot vào thẳng từ TAG Root về từng node **chỉ khi** hàng chờ rỗng và không còn `DeleteMin` đang chạy trên mạng; khi nhận tín hiệu cao tải (`fastPathSlotBudget = 0`) lập tức thu hồi cục bộ đồng bộ (`_fastPathExplicitlyRevoked`) mà không chờ nhịp TAG kế tiếp.
  - **`7C — Bộ Điều tiết Lưu lượng Kiểm soát bằng AI (`AiTrafficRegulator` + `DistributedTrafficRegulatorService`):`** Phân loại 3 chế độ `Low` / `Normal` / `HighSurge` có *hysteresis* (2 cửa sổ xác nhận cao tải, tạm dừng fast-path ngay ở cảnh báo đầu; 3 cửa sổ `Healthy` thấp tải mới mở rộng `+10%`/cửa sổ và chỉ mở `fastPathSlots` sau khi cạn hàng), khóa cứng công thức an toàn `effectiveTarget = min(clamp(AI_Target, C_min, C_max), deterministicSafeTarget)`, lộ trình 3 cấp `Shadow → Advisory → BoundedAuto` (yêu cầu model SHA-256 đã pin + canary allowlist), kill switch tức thì và fallback tự động về bộ điều khiển thích ứng xác định khi model lỗi, quá hạn (`Stale`), `confidence`/`dataQuality` thấp hoặc tín hiệu sức khỏe DB/Worker suy giảm (`Degraded`/`Stopped`). Bổ sung endpoint giám sát `GET /api/v1/management/event-sessions/{sessionId}/waiting-room-policy/ai-control`, 5 metric Prometheus `tixflow_dvwr_*` và tích hợp `tixflow-frontend` (hiển thị nhãn vào thẳng tải thấp / cao tải điều tiết AI và tôn trọng giãn nhịp polling đến 8.000ms).
  - **Lỗi phân tán thực tế được DST phát hiện & sửa triệt để trong `DVWR-P7`:**
    1. *Bảo toàn `DeleteMin` đang trên đường truyền giữa các nhịp TAG:* Bổ sung bộ đếm `DispatchedDeleteMins` / `CompletedDeleteMins` reset theo epoch cây khung vào `TagAggregateCounts.InFlightDeleteMinCount`, triệt tiêu hoàn toàn hiện tượng vượt `TargetUserCount` (`DstPassExpiryTests`) khi nhịp TAG tiếp theo trùng lúc burst `DeleteMin` cũ chưa xả xong.
    2. *Retry gia nhập cụm khi nút bootstrap crash giữa đường truyền:* Bổ sung cơ chế retry `RequestJoin` định kỳ trong `DstSimulationEngine` (khớp `NodeBootstrapHostedService` thực tế), giải quyết dứt điểm ca biên `TINF_U2500_C5` seed `12172550271879512393`.

---

## 1. Lệnh chạy Tái lập & Minh chứng Release

### Backend (`tixflow-backend`)
```powershell
dotnet build TixFlow.sln -c Release

dotnet test tests\TixFlow.Api.Tests\TixFlow.Api.Tests.csproj -c Release --no-build `
  --filter "FullyQualifiedName~TixFlow.Api.Tests.Dvwr|FullyQualifiedName~WaitingRoomFairnessAndEstimatesTests|FullyQualifiedName~WaitingRoomDeterministicSimulationTests" `
  --logger "trx;LogFileName=dvwr-phase7-runtime-20261219.trx" `
  --logger "console;verbosity=normal"

dotnet test tests\TixFlow.WaitingRoom.SimTests\TixFlow.WaitingRoom.SimTests.csproj -c Release --no-build `
  --logger "trx;LogFileName=dvwr-phase7-dst-20261219.trx" `
  --logger "console;verbosity=normal"
```

| Thông số xác minh Backend | Giá trị thực đo |
|---|---|
| **Cấu hình build toàn solution (`TixFlow.sln`)** | `Release` (`net8.0`, 10/10 project, `TreatWarningsAsErrors=true`) |
| **Cảnh báo / Lỗi biên dịch** | **0 Warning(s), 0 Error(s)** |
| **Suite `TixFlow.Api.Tests` (DVWR + Live 3-Node + AI Control + Regression)** | **100 Passed / 0 Failed / 0 Skipped** (14,04 giây) |
| **SHA-256 TRX (`dvwr-phase7-runtime-20261219.trx`)** | `46281AAF9B6861F2829B9AFF09BCCB8B7C106FA4E5EF7A505FDC01989115D36D` |
| **Suite `TixFlow.WaitingRoom.SimTests` (27 ô Koopmans + 5k/10k user + DVWR-P7)** | **51 Passed / 0 Failed / 0 Skipped** (2 phút 38 giây) |
| **SHA-256 TRX (`dvwr-phase7-dst-20261219.trx`)** | `2433EEFB75C248E2D6B8BE34EFE7E2499932E9AC9DCD43CFADF146B8A10A3076` |

### Frontend (`tixflow-frontend`)
```powershell
node --test scripts/waiting-room-estimates.test.mjs
npm run lint
npm run build
```

| Thông số xác minh Frontend | Giá trị thực đo |
|---|---|
| **Unit tests (`waiting-room-estimates.test.mjs`)** | **8 Passed / 0 Failed** (262 ms) |
| **TypeScript (`npm run lint` / `tsc --noEmit`)** | **0 Error(s)** |
| **Production build (`next build --webpack`, Next 16.4.6)** | **Compiled & Generated 24/24 static/dynamic routes cleanly** |

---

## 2. Chi tiết 5 Cổng Nghiệm thu của `DVWR-P7`

| Bộ kiểm thử | Số ca | Kết quả | Tiêu chí Exit Gate được chứng minh |
|---|---:|---|---|
| [DvwrProductionEnhancementsTests.cs](../../tests/TixFlow.Api.Tests/Dvwr/DvwrProductionEnhancementsTests.cs) | 6 | **6/6 PASS** | **(1)** `JoinTimeHistogram` gộp 8 node 800 user giảm MAE top-10 hơn 10× so với `local_pos * N` ($\le 1{,}0$ vs $\ge 10{,}0$); **(2)** TAG phân bổ đều fast-path slot trên cây 5 node chỉ khi hàng rỗng và thu hồi tức thì khi `HighSurge`; **(3)** `AiTrafficRegulator` thu hồi fast-path, co hẹp `-20%` `desired_user_count` và giãn refresh *trước khi* DB suy giảm; **(4)** Hậu cao điểm dùng hysteresis 3 cửa sổ `Healthy`, chống dao động khi gặp nhiễu, mở rộng `+10%`/bước; **(5)** `Shadow`/`Advisory` không đổi tải thật; tiêm 6 dạng lỗi (`Unavailable`, `Stale`, `LowConfidence`, `UnpinnedModel`, `KillSwitch`, `HealthVeto Degraded/Stopped`) đều fallback an toàn. |
| [DvwrPhase7LiveClusterTests.cs](../../tests/TixFlow.Api.Tests/Dvwr/DvwrPhase7LiveClusterTests.cs) | 3 | **3/3 PASS** | Cụm **3 tiến trình Kestrel HTTP thật**: (1) AI Low-Traffic phát `FastPathGranted = true` nhận Pass tức thì qua Hold Gate & `ReleasePassAsync`, sau đó AI HighSurge lập tức thu hồi fast-path, siết `desired_user_count` `-20%` và kéo giãn `NextRefreshTimeMs` lên `4.800ms`; (2) TAG histogram 30 user cho top-10 MAE $\le 2{,}5$ và CheckIn đơn điệu qua HTTP thật; (3) Kết hợp Pass vào thẳng + Pass qua hàng chờ tranh 1 vé cuối → **`oversold = 0`**. |
| [DstPhase7ProductionEnhancementsTests.cs](../../tests/TixFlow.WaitingRoom.SimTests/Tests/DstPhase7ProductionEnhancementsTests.cs) | 2 | **2/2 PASS** | Mô phỏng xác định **1ms-tick trên cụm 8 node**: (1) TAG histogram giảm MAE top-10 từ `4,50` xuống $\le 1{,}0$; (2) Kịch bản biến thiên 3 pha **Low (Fast-path) → Flash Surge (AI co hẹp + giãn poll) → Fault Injection (Stale fallback) → Post-Surge Low (3 cửa sổ phục hồi + mở lại fast-path)** đạt 0 lỗi bất biến và **Normalized Kendall-Tau $\tau \le 0{,}005$**. |
| `tixflow-frontend/scripts/waiting-room-estimates.test.mjs` | 8 | **8/8 PASS** | Xác minh xoay vòng ticket DVWR, chuẩn hóa `TrafficRegime` (`Low`/`Normal`/`HighSurge`) và `computeAdaptivePollDelayMs` tôn trọng giãn nhịp cao tải đến 8.000ms kèm jitter. |
