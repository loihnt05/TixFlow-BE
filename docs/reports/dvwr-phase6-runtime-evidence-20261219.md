# Báo cáo Minh chứng Kiểm thử Node Runtime HTTP, Sticky Router & Tích hợp TixFlow (`DVWR-P6`)

- **Ngày kiểm chứng:** 19/12/2026
- **Phạm vi:**
  - **`src/TixFlow.WaitingRoom.Node`:** Tiến trình HTTP Kestrel độc lập chạy lõi `TixFlow.WaitingRoom.Core`, hỗ trợ đa `eventSessionId` (`ClusterSessionManager`, `SessionWaitingRoomInstance`), kênh gửi nội cụm phi đồng bộ không chặn (`HttpClusterDispatcher`), khám phá peer động (`NodePeerDirectory`, `NodeBootstrapHostedService`), xác thực bí mật cụm so sánh constant-time (`X-Cluster-Secret`), vòng lặp định thời TAG/SWIM/Cleanup (`NodeTimerHostedService`), đầy đủ API nội cụm (`/internal/*`) và API client (`/cluster/*`).
  - **`src/TixFlow.Api`:** Công tắc Dual-Engine `WaitingRoom:Engine = RedisFifo | DistributedQpid` (`WaitingRoomEngineOptions`), bộ định tuyến dính + tự failover re-queue (`DistributedWaitingRoomRouter`), sổ cái khóa 1-1 Pass-Hold (`DistributedPassIntentLedger`), tích hợp `/api/v1/waiting-room/join`, `/status`, `/leave`, `DELETE /{queueId}`, `/active/{holdId}/heartbeat`, cầu nối xác minh chữ ký HMAC `WaitingRoomPass` & giải phóng slot tại `BookingAdmissionGate`, và đồng bộ policy từ `WaitingRoomController`.
  - **`tixflow-frontend`:** Lưu & xoay vòng `Ticket` ký mật mã kèm header `X-Waiting-Room-Ticket` (`lib/waiting-room.ts`, `lib/waiting-room-estimates.ts`), giữ đơn điệu `positionEstimate` qua `sessionStorage`, hiển thị trạng thái tự động chuyển nút dự phòng trên `WaitingRoomPanel` (`components/checkout/waiting-room-panel.tsx`), tương thích ngược 100% với nhánh đối chứng `RedisFifo`.

---

## 1. Lệnh chạy Tái lập & Minh chứng Release

### Backend (`tixflow-backend`)
```powershell
dotnet build TixFlow.sln -c Release
dotnet test tests\TixFlow.Api.Tests\TixFlow.Api.Tests.csproj -c Release --no-build `
  --filter "FullyQualifiedName~TixFlow.Api.Tests.Dvwr|FullyQualifiedName~WaitingRoomFairnessAndEstimatesTests|FullyQualifiedName~WaitingRoomDeterministicSimulationTests" `
  --logger "trx;LogFileName=dvwr-phase6-runtime-20261219.trx" `
  --logger "console;verbosity=normal"
```

| Thông số xác minh Backend | Giá trị thực đo |
|---|---|
| **Cấu hình build toàn solution (`TixFlow.sln`)** | `Release` (`net8.0`, 10/10 project, `TreatWarningsAsErrors=true`) |
| **Cảnh báo / Lỗi biên dịch** | **0 Warning(s), 0 Error(s)** |
| **Tổng số ca kiểm thử chạy** | **91** (**58** DVWR Core + Node Runtime + Live 3-Node + Hold Gate + **33** hồi quy Fairness & Baseline) |
| **Kết quả** | **91 Passed / 0 Failed / 0 Skipped** (15,93 giây) |
| **Artifact TRX cục bộ** | `tests/TixFlow.Api.Tests/TestResults/dvwr-phase6-runtime-20261219.trx` *(bị `.gitignore` loại khỏi Git)* |
| **SHA-256 của TRX** | `34ABAC352641D2E094BB8BF9AB7EFE4D7EE34485C319742A89636BB554CA8925` |

### Frontend (`tixflow-frontend`)
```powershell
node --test scripts/waiting-room-estimates.test.mjs
npm run lint
npm run build
```

| Thông số xác minh Frontend | Giá trị thực đo |
|---|---|
| **Unit tests (`waiting-room-estimates.test.mjs`)** | **6 Passed / 0 Failed** (130 ms) |
| **TypeScript (`npm run lint` / `tsc --noEmit`)** | **0 Error(s)** |
| **Production build (`next build --webpack`, Next 16.4.6)** | **Compiled & Generated 24/24 static/dynamic routes cleanly** |

---

## 2. Chi tiết Bộ Kiểm thử Mới của `DVWR-P6`

| Bộ kiểm thử | Số ca | Kết quả | Nội dung cổng nghiệm thu được chứng minh |
|---|---:|---|---|
| [DvwrNodeRuntimeUnitTests.cs](../../tests/TixFlow.Api.Tests/Dvwr/DvwrNodeRuntimeUnitTests.cs) | 4 | **4/4 PASS** | `NodePeerDirectory` đăng ký/gộp/bảo vệ nút chính; kiểm tra biên khóa ≥32B & timer trong `NodeRuntimeOptions`; vòng đời `Join → Evict → CheckIn → Leave → PassRefresh → PassRelease` trên `SessionWaitingRoomInstance`; `DistributedPassIntentLedger` cho phép retry idempotent và chặn tái sử dụng 1 Pass cho 2 Hold intent khác nhau. |
| [DvwrLiveThreeNodeClusterTests.cs](../../tests/TixFlow.Api.Tests/Dvwr/DvwrLiveThreeNodeClusterTests.cs) | 3 | **3/3 PASS** | Khởi chạy **3 tiến trình Kestrel HTTP thật** trên TCP localhost: (1) xác thực `X-Cluster-Secret` trả `401`/`403`/`200` với 3 peer; (2) phân tải `Join` qua nhiều node sống và xả bằng TAG trên HTTP thật; (3) **tắt nóng 1 node Kestrel giữa lúc 18 user đang xếp hàng** → SWIM trên 2 node sống phát hiện và chữa cây khung về 2 node → `DistributedWaitingRoomRouter` tự failover re-queue giữ nguyên tuyệt đối `JoinTimeMs` đã ký (`RequeuedOnFailover = true`) → toàn bộ 18 user nhận Pass hợp lệ. |
| [DvwrHoldGateAndConcurrencyTests.cs](../../tests/TixFlow.Api.Tests/Dvwr/DvwrHoldGateAndConcurrencyTests.cs) | 3 | **3/3 PASS** | (1) Chặn triệt để `Ticket` giả làm `Pass`, chữ ký giả mạo, sai `eventSessionId`, sai `subject` và dùng lại `Pass` cho intent khác; (2) Giải phóng `Pass` trên cụm 3 node sống (`ReleasePassAsync`) lập tức mở slot để TAG xả người thứ 2 khi `desiredUserCount = 1`; (3) **100 user đồng thời** có Pass hợp lệ từ cụm 3 node sống tranh **1 vé GA cuối cùng** → đúng 1 người thắng, 99 từ chối, **`oversold = 0`**. |
| `tixflow-frontend/scripts/waiting-room-estimates.test.mjs` | 6 | **6/6 PASS** | Tương thích ngược giữa UUID cũ (`RedisFifo`) và JSON lưu `Ticket` ký mật mã (`DistributedQpid`), xoay vòng ticket sau CheckIn và kẹp đơn điệu vị trí hiển thị. |
