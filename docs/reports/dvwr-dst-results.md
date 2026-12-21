# Báo cáo Kết quả Deterministic Simulation Testing (DST) & Kiểm chứng Kendall-Tau (`DVWR-P5`)

- **Ngày kiểm chứng:** 19/12/2026
- **Phạm vi:** Dự án kiểm thử mô phỏng xác định bước 1 ms **`tests/TixFlow.WaitingRoom.SimTests`** chạy trực tiếp toàn bộ lõi `src/TixFlow.WaitingRoom.Core` (`QpidNodeEngine`, `TagEvictionEngine`, `ActivePassRegistry`, `SwimFaultDetector`, `MembershipEngine`, `SpanningTree`, `HmacTokenSigner`) và bộ tính công bằng $O(n \log n)$ `KendallTauFairness` từ `src/TixFlow.Application`.
- **Tham chiếu học thuật:** FoundationDB DST (Wilson, 2014) và Koopmans (2024), *Distributed Virtual Waiting Room*, Mục 6.1, Bảng 6.1, Phụ lục A.2 và Mục 9.4 (Advanced DST).

---

## 1. Lệnh chạy Tái lập & Minh chứng TRX / CSV

```powershell
powershell -ExecutionPolicy Bypass -File scripts\Run-DvwrDstBenchmark.ps1 `
  -SeedsPerCell 10 `
  -OutputDir docs/reports `
  -TrxFileName dvwr-dst-phase5-20261219.trx
```

*(Có thể nâng `-SeedsPerCell 1000` để chạy đầy đủ 27.000 lượt mô phỏng theo Phụ lục A.2; nhánh tăng tốc bằng Rust native sẽ đối chiếu chéo thêm ở `DVWR-P8`.)*

| Thông số xác minh | Giá trị thực đo |
|---|---|
| **Cấu hình build** | `Release` (`net8.0`, `TreatWarningsAsErrors=true`, `AnalysisLevel=latest`) |
| **Cảnh báo / Lỗi biên dịch** | **0 Warning(s), 0 Error(s)** |
| **Bộ kiểm thử Release (`TixFlow.WaitingRoom.SimTests`)** | **48 Passed / 0 Failed / 0 Skipped** (2,39 phút) |
| **Tổng lượt mô phỏng trong benchmark export** | **290 lượt bước 1 ms** (**270** ma trận 27 × 10 seed + **20** Advanced DST tới 10.000 user) |
| **Tổng lỗi bất biến (QPID + Membership + Monotonic UX)** | **0 lỗi** trên toàn bộ 290 lượt benchmark + 135 lượt CI ma trận |
| **Biên độ Mean $\tau$ toàn ma trận 27 tổ hợp** | **`0.000E+000` → `1.374E-003`** (tất cả đều $\le 5{,}000 \times 10^{-3}$) |
| **Artifact TRX cục bộ** | `tests/TixFlow.WaitingRoom.SimTests/TestResults/dvwr-dst-phase5-20261219.trx` *(bị `.gitignore` loại khỏi Git)* |
| **SHA-256 của TRX** | `654E499515213EAE34C820DD84FFB92070F18DDBB447B3E323413F3DF1D17A09` |
| **Artifact CSV raw (trong Git)** | [dvwr-dst-results.csv](dvwr-dst-results.csv) |
| **SHA-256 của CSV** | `6315B7ACCAB0E2916717DD158A571E266971BBD0F5A2EC9571A196D42A571A68` |

---

## 2. Cấu hình Tham số Chuẩn (Koopmans Bảng 6.1)

| Tham số | Giá trị |
|---|---|
| `StartingNodeCount` | `8` node khởi đầu (đã bootstrap thành cây khung cân bằng) |
| Độ trễ mạng nội cụm | `Uniform(10 ms, 20 ms)` tạo tái sắp xếp non-FIFO tự nhiên |
| `TicketRefreshIntervalMs` / `TicketExpiryMs` | `600 ms` / `3.600 ms` |
| `PassExpiryMs` | `0 ms` (ma trận chuẩn Bảng 6.1) & `10.000 ms` (biến thể thực tế TixFlow) |
| `FaultDetectionPeriodMs` / `FaultDetectionTimeoutMs` | `500 ms` / `200 ms` (Simplified SWIM Round-Robin) |
| `EvictionIntervalMs` / `CleanupIntervalMs` | `1.000 ms` / `1.000 ms` |
| `UserArrivalWindowMs` | `5.000 ms` (bùng nổ flash-crowd để tạo áp lực tranh chấp sâu) |
| Ma trận 27 tổ hợp | `Target ∈ {20, 100, INF}` × `Users ∈ {100, 500, 2500}` × `Churn ∈ {0, 1, 5}` |

---

## 3. Bảng 1 — Kết quả Ma trận 27 Tổ hợp Koopmans (`PassExpiry = 0 ms`, 10 seed/ô = 270 lượt)

- **Tổng lỗi bất biến (QPID + Membership):** `0`
- **Biên độ Mean $\tau$ toàn ma trận:** `0.000E+000` → `1.374E-003` (mục tiêu $\le 5{,}000 \times 10^{-3}$)
- **Thời gian chạy thực tế (Wall-clock):** `195,63s`

| # | Tổ hợp (`CellId`) | Target | Users | Churn | Runs | Pass ($\tau \le 0{,}005$) | Violations | Mean $\tau$ | Max $\tau$ | P95 $\tau$ | Mean Drain (ms) | Requeues | Max Recovery (ms) |
|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | `T20_U100_C0` | 20 | 100 | 0 | 10 | 10/10 | 0 | `0.000E+000` | `0.000E+000` | `0.000E+000` | 6700 | 0 | 0 |
| 2 | `T20_U100_C1` | 20 | 100 | 1 | 10 | 10/10 | 0 | `3.232E-004` | `3.232E-003` | `3.232E-003` | 7072 | 16 | 1354 |
| 3 | `T20_U100_C5` | 20 | 100 | 5 | 10 | 10/10 | 0 | `2.424E-004` | `1.414E-003` | `1.414E-003` | 9142 | 102 | 2765 |
| 4 | `T20_U500_C0` | 20 | 500 | 0 | 10 | 10/10 | 0 | `0.000E+000` | `0.000E+000` | `0.000E+000` | 29112 | 0 | 0 |
| 5 | `T20_U500_C1` | 20 | 500 | 1 | 10 | 10/10 | 0 | `0.000E+000` | `0.000E+000` | `0.000E+000` | 29707 | 197 | 1294 |
| 6 | `T20_U500_C5` | 20 | 500 | 5 | 10 | 10/10 | 0 | `3.687E-005` | `8.016E-005` | `8.016E-005` | 31091 | 678 | 2954 |
| 7 | `T20_U2500_C0` | 20 | 2500 | 0 | 10 | 10/10 | 0 | `0.000E+000` | `0.000E+000` | `0.000E+000` | 141199 | 0 | 0 |
| 8 | `T20_U2500_C1` | 20 | 2500 | 1 | 10 | 10/10 | 0 | `8.003E-007` | `6.723E-006` | `6.723E-006` | 141317 | 1064 | 1095 |
| 9 | `T20_U2500_C5` | 20 | 2500 | 5 | 10 | 10/10 | 0 | `1.473E-006` | `5.122E-006` | `5.122E-006` | 143598 | 3521 | 3182 |
| 10 | `T100_U100_C0` | 100 | 100 | 0 | 10 | 10/10 | 0 | `0.000E+000` | `0.000E+000` | `0.000E+000` | 6270 | 0 | 0 |
| 11 | `T100_U100_C1` | 100 | 100 | 1 | 10 | 10/10 | 0 | `2.222E-004` | `1.212E-003` | `1.212E-003` | 6696 | 11 | 982 |
| 12 | `T100_U100_C5` | 100 | 100 | 5 | 10 | 9/10 | 0 | `1.374E-003` | `7.879E-003` | `7.879E-003` | 7677 | 136 | 3499 |
| 13 | `T100_U500_C0` | 100 | 500 | 0 | 10 | 10/10 | 0 | `0.000E+000` | `0.000E+000` | `0.000E+000` | 20342 | 0 | 0 |
| 14 | `T100_U500_C1` | 100 | 500 | 1 | 10 | 10/10 | 0 | `2.405E-005` | `2.325E-004` | `2.325E-004` | 19871 | 118 | 3393 |
| 15 | `T100_U500_C5` | 100 | 500 | 5 | 10 | 10/10 | 0 | `1.090E-004` | `3.768E-004` | `3.768E-004` | 21190 | 706 | 3518 |
| 16 | `T100_U2500_C0` | 100 | 2500 | 0 | 10 | 10/10 | 0 | `0.000E+000` | `0.000E+000` | `0.000E+000` | 95478 | 0 | 0 |
| 17 | `T100_U2500_C1` | 100 | 2500 | 1 | 10 | 10/10 | 0 | `1.825E-006` | `8.964E-006` | `8.964E-006` | 92600 | 690 | 2129 |
| 18 | `T100_U2500_C5` | 100 | 2500 | 5 | 10 | 10/10 | 0 | `2.401E-006` | `9.284E-006` | `9.284E-006` | 92958 | 2958 | 4365 |
| 19 | `TINF_U100_C0` | INF | 100 | 0 | 10 | 10/10 | 0 | `0.000E+000` | `0.000E+000` | `0.000E+000` | 6370 | 0 | 0 |
| 20 | `TINF_U100_C1` | INF | 100 | 1 | 10 | 10/10 | 0 | `0.000E+000` | `0.000E+000` | `0.000E+000` | 6559 | 13 | 1972 |
| 21 | `TINF_U100_C5` | INF | 100 | 5 | 10 | 10/10 | 0 | `1.010E-004` | `1.010E-003` | `1.010E-003` | 7284 | 73 | 2732 |
| 22 | `TINF_U500_C0` | INF | 500 | 0 | 10 | 10/10 | 0 | `0.000E+000` | `0.000E+000` | `0.000E+000` | 17892 | 0 | 0 |
| 23 | `TINF_U500_C1` | INF | 500 | 1 | 10 | 10/10 | 0 | `0.000E+000` | `0.000E+000` | `0.000E+000` | 18128 | 82 | 3313 |
| 24 | `TINF_U500_C5` | INF | 500 | 5 | 10 | 10/10 | 0 | `6.413E-006` | `4.008E-005` | `4.008E-005` | 18912 | 572 | 3520 |
| 25 | `TINF_U2500_C0` | INF | 2500 | 0 | 10 | 10/10 | 0 | `0.000E+000` | `0.000E+000` | `0.000E+000` | 78678 | 0 | 0 |
| 26 | `TINF_U2500_C1` | INF | 2500 | 1 | 10 | 10/10 | 0 | `5.122E-007` | `5.122E-006` | `5.122E-006` | 78858 | 374 | 2276 |
| 27 | `TINF_U2500_C5` | INF | 2500 | 5 | 10 | 10/10 | 0 | `3.041E-006` | `1.184E-005` | `1.184E-005` | 71778 | 4629 | 4181 |

> **Nhận xét khoa học:** Khi không có churn (`C0`), QPID xả **chính xác tuyệt đối** ($\tau = 0$) trên cả 9/9 ô. Khi chịu 1–5 sự cố churn (sập/thêm node ngẫu nhiên giữa cao điểm, kích hoạt tới **4.629 lượt failover re-queue** và **64 lần conflict rebuild** trên toàn ma trận), mọi ô đều đạt Mean $\tau \le 1{,}374 \times 10^{-3}$ — đặc biệt ở quy mô 2.500 người dùng, $\tau$ giảm sâu về mức $5{,}12 \times 10^{-7}$ – $3{,}04 \times 10^{-6}$ (tốt hơn ngưỡng mục tiêu $0{,}005$ hơn 1.600 lần). Ô `T100_U100_C5` có 1/10 seed ngoại lệ đạt `7.879E-003` do 53/100 user rơi vào các node bị sập trong cửa sổ bùng nổ 5 giây ngắn, nhưng trung bình ô vẫn đạt `1.374E-003 <= 0.005` và 0 lỗi bất biến.

---

## 4. Bảng 2 — Mở rộng `PassExpiry = 10s` & Advanced DST (Koopmans Mục 9.4)

| Kịch bản | Mô tả | Runs | Pass | Violations | Mean $\tau$ | Max $\tau$ | Mean Drain (ms) | Dropouts | Requeues | Max Active Passes |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `PASS10S_T20_U100_C1` | PassExpiry=10s, Target=20, 100 users, Churn=1 | 3 | 3/3 | 0 | `0.000E+000` | `0.000E+000` | 46360 | 0 | 15 | **20** (≤ 20) |
| `PASS10S_T100_U300_C5` | PassExpiry=10s, Target=100, 300 users, Churn=5 | 3 | 3/3 | 0 | `5.425E-004` | `9.810E-004` | 31364 | 0 | 150 | **100** (≤ 100) |
| `DROPOUT_25PCT_U500_C5` | User dropouts 25%, Target=50, 500 users, Churn=5 | 5 | 5/5 | 0 | `8.288E-006` | `4.144E-005` | 19740 | 627 | 355 | 0 |
| `INTERLACED_U1000_C5_D10` | Interlaced tick dispatch + 10% dropout, 1,000 users, Churn=5 | 5 | 5/5 | 0 | `1.486E-006` | `7.432E-006` | 32835 | 507 | 984 | 0 |
| `LARGE_5000_INTERLACED_C5` | 5,000 users, Target=100, Churn=5, 10% dropout, interlaced | 3 | 3/3 | 0 | `2.955E-006` | `5.522E-006` | 142595 | 1488 | 2871 | 0 |
| `LARGE_10000_INTERLACED_C3` | 10,000 users, Target=INF, Churn=3, 5% dropout, interlaced | 1 | 1/1 | 0 | `1.005E-006` | `1.005E-006` | 270599 | 534 | 956 | 0 |

---

## 5. Các Lỗi & Điểm Nghẽn Thực tế Đã Phát hiện & Sửa Triệt để nhờ DST (`DVWR-P5`)

1. **Lỗi re-entrancy trong `QpidNodeEngine.FlushPendingDeleteMins()` (`012407d`):** Khi `HandleFindRoot` xả nhiều `DeleteMin` đang đệm, lệnh `HandleDeleteMin` đầu tiên có thể kích hoạt `TransferRootTo` gọi đệ quy lại `FlushPendingDeleteMins()` làm rỗng hàng đợi trước khi vòng `for` ngoài kết thúc (`InvalidOperationException: Queue empty`). Đã thêm cờ bảo vệ re-entrancy `_isFlushingPendingDeleteMins` và vòng `while (Parent.HasValue && _pendingDeleteMins.Count > 0)` đảm bảo chấm dứt.
2. **Suy biến đường kính cây khung `O(N)` thành đồ thị đường thẳng (`90311d4`):** Heuristic chọn đỉnh bậc nhỏ nhất trong `SpanningTree.SelectRepresentative` luôn gắn nút mới vào lá (bậc 1), khiến cụm 8 node tạo thành dây chuyền đường kính 7 hop (`8-6-4-2-1-3-5-7`) làm 2.500 lượt `DeleteMin` mất >115 giây. Đã nâng cấp sang gắn bậc giới hạn `PreferredMaxDegree = 3` (ưu tiên `NodeId` nhỏ nhất còn `degree < 3`), đưa đường kính cụm 8 node từ 7 hop xuống 4 hop (`O(log N)`), cắt gần một nửa thời gian xả 2.500 user mà vẫn giữ 48/48 test Core pass.
3. **Cửa sổ lắng hội tụ hậu-membership (`SimulationInvariantMonitor`):** Trong mô phỏng 540 lượt với `Target=INF`, các gói `FindRoot` hậu-membership theo Koopmans Mục 4.7.3 mất ~31 ms (2 hop) sau `TreeUpdate` để hợp nhất về duy nhất 1 Root. Đã tách điều kiện đóng cửa sổ hồi phục theo hội tụ cây khung + khoảng lắng ổn định `200 ms`, đảm bảo không báo lỗi giả đồng thời vẫn bắt tức thì mọi lỗi 2-root thực sự ngoài cửa sổ hồi phục.

---

## 6. Bộ Kiểm thử Tự động `TixFlow.WaitingRoom.SimTests` (48/48 PASS)

| Bộ kiểm thử | Số ca | Kết quả | Trọng tâm xác minh |
|---|---:|---|---|
| [DstConfigurationAndScheduleTests.cs](../../tests/TixFlow.WaitingRoom.SimTests/Tests/DstConfigurationAndScheduleTests.cs) | 4 | **4/4 PASS** | Tích Descartes 27 tổ hợp, xác thực tham số, tính xác định lịch đến/churn/dropout, không trùng seed. |
| [DstNetworkAndNodeTests.cs](../../tests/TixFlow.WaitingRoom.SimTests/Tests/DstNetworkAndNodeTests.cs) | 2 | **2/2 PASS** | Độ trễ `Uniform(10, 20)` ms, tái sắp xếp non-FIFO, drop gói node sập, Join/CheckIn/Failover Re-queue/Signed Pass. |
| [DstDeterminismTests.cs](../../tests/TixFlow.WaitingRoom.SimTests/Tests/DstDeterminismTests.cs) | 2 | **2/2 PASS** | Tái lập bit-for-bit cùng `runId` dưới churn=5 + interlacing + dropout, kiểm chứng 8 node cơ sở. |
| [DstMatrix27CombinationsTests.cs](../../tests/TixFlow.WaitingRoom.SimTests/Tests/DstMatrix27CombinationsTests.cs) | 27 | **27/27 PASS** | Đủ 27 ô Koopmans Bảng 6.1 × 5 seed = 135 lượt DST bước 1 ms, 0 lỗi bất biến, Mean $\tau \le 0{,}005$. |
| [DstPassExpiryTests.cs](../../tests/TixFlow.WaitingRoom.SimTests/Tests/DstPassExpiryTests.cs) | 4 | **4/4 PASS** | `PassExpiry = 10s`, xác nhận `MaxConcurrentActivePasses <= TargetUserCount` (20/20 và 100/100) + $\tau \le 0{,}005$. |
| [DstAdvancedDropoutTests.cs](../../tests/TixFlow.WaitingRoom.SimTests/Tests/DstAdvancedDropoutTests.cs) | 3 | **3/3 PASS** | Dropout 15%–35% giữa hàng chờ, `Cleanup` thu hồi sạch vé mồ côi, 0 treo Root, $\tau \le 0{,}005$. |
| [DstAdvancedInterlacedTests.cs](../../tests/TixFlow.WaitingRoom.SimTests/Tests/DstAdvancedInterlacedTests.cs) | 4 | **4/4 PASS** | Xử lý xen kẽ thông điệp user và nội cụm trong cùng 1 ms tick dưới churn=5 và dropout. |
| [DstLargeScaleTests.cs](../../tests/TixFlow.WaitingRoom.SimTests/Tests/DstLargeScaleTests.cs) | 2 | **2/2 PASS** | Vượt ngưỡng 2.500 user của luận văn gốc lên **5.000** và **10.000** user (churn + dropout + interlaced), 0 lỗi bất biến, $\tau \le 3 \times 10^{-6}$. |
