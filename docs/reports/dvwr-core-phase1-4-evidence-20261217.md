# Báo cáo Minh chứng Kiểm thử Lõi Distributed Virtual Waiting Room (`DVWR-P1` → `DVWR-P4`)

- **Ngày kiểm chứng:** 17/12/2026
- **Phạm vi:** Toàn bộ lõi xác định thuần .NET 8 `src/TixFlow.WaitingRoom.Core` (0 dependency NuGet ngoài BCL, `TreatWarningsAsErrors=true`, `AnalysisLevel=latest`), bao gồm 4 giai đoạn nền tảng:
  - **`DVWR-P1`:** Khung xác định (`ISimulationClock`, `SeededRandom` SplitMix64, `INodeTransport`), khóa trọng số 3 thành phần `QueueWeight(JoinTimeMs, TicketId, NodeId)`, cấu trúc `WaitingRoomTicket`/`WaitingRoomPass`, hợp đồng `Join`/`CheckIn`/`Leave` và `HmacTokenSigner` (HMAC-SHA256 + domain separation + key rotation + constant-time verify).
  - **`DVWR-P2`:** Modified QPID (`LocalTicketQueue`, `QpidMessages` bỏ return payload trên `DeleteMin`, `PeerSequenceTracker` chống non-FIFO, `QpidWeightTable` lazy update, `QpidNodeEngine` kèm `RequiredSequence` phân biệt burst với non-FIFO overtake, `QpidInvariantChecker`).
  - **`DVWR-P3`:** Xả hàng phân tán bằng TAG (`ActivePassRegistry`, `TagMessages`, `TagEvictionEngine` chỉ chạy tại QPID Root, xử lý chồng lấn theo `iteration`, xả `min(waiting, desired - active)`, dọn hết hạn và đổi `DesiredUserCount` động).
  - **`DVWR-P4`:** Simplified SWIM (`SwimFaultDetector` Round-Robin Probe Target Selection, direct broadcast, không delay suspicion) và Dynamic Spanning Tree Membership (`SpanningTree`, `MembershipEngine` với stashing early updates, bầu lại QPID parent, tái tạo xác định `ReconstructFromScratch` khi xung đột cùng `IterationNumber`, và `MembershipInvariantChecker`).

---

## 1. Lệnh chạy & Minh chứng TRX (Tái lập được)

```powershell
dotnet test tixflow-backend\tests\TixFlow.Api.Tests\TixFlow.Api.Tests.csproj `
  -c Release --no-build `
  --filter "FullyQualifiedName~TixFlow.Api.Tests.Dvwr|FullyQualifiedName~WaitingRoomFairnessAndEstimatesTests|FullyQualifiedName~WaitingRoomDeterministicSimulationTests" `
  --logger "trx;LogFileName=dvwr-core-phase1-4-20261217.trx" `
  --logger "console;verbosity=normal"
```

| Thông số xác minh | Giá trị thực đo |
|---|---|
| **Cấu hình build** | `Release` (`net8.0`, SDK `10.0.302`, `TreatWarningsAsErrors=true`) |
| **Cảnh báo / Lỗi biên dịch** | **0 Warning(s), 0 Error(s)** |
| **Tổng số ca kiểm thử chạy** | **81** (**48** DVWR Core + **33** hồi quy Fairness & DST baseline) |
| **Kết quả** | **81 Passed / 0 Failed / 0 Skipped** |
| **Tổng thời gian chạy** | **3,4794 giây** |
| **Artifact TRX cục bộ** | `tests/TixFlow.Api.Tests/TestResults/dvwr-core-phase1-4-20261217.trx` *(bị `.gitignore` loại khỏi Git)* |
| **SHA-256 của TRX** | `AE4B491EA40251649B8DB5FD4B120570525A388F5596ED73936EB7A1551194D3` |

---

## 2. Chi tiết Kết quả theo Từng Bộ Kiểm thử

| Giai đoạn | Bộ kiểm thử (`TixFlow.Api.Tests.Dvwr`) | Số ca | Kết quả | Thời gian tiêu biểu | Nội dung bất biến được chứng minh |
|---|---|---:|---|---|---|
| **DVWR-P1** | [DvwrPrimitivesAndWeightTests.cs](../../tests/TixFlow.Api.Tests/Dvwr/DvwrPrimitivesAndWeightTests.cs) | 6 | **6/6 PASS** | 1–3 ms/ca | Thứ tự số `NodeId`, so sánh big-endian `TicketIdentifier`, đồng hồ đơn điệu, tái lập bit-for-bit `SeededRandom`, thứ tự toàn phần 3 thành phần `QueueWeight` và quy ước nhánh rỗng `null`. |
| **DVWR-P1** | [DvwrTokenSignerTests.cs](../../tests/TixFlow.Api.Tests/Dvwr/DvwrTokenSignerTests.cs) | 14 | **14/14 PASS** | <1–76 ms/ca | Round-trip `Ticket`/`Pass`, chống tráo loại token (`TICKET` vs `PASS`), phát hiện sửa `joinMs`/MAC, biên hết hạn, ràng buộc `EventSessionId`/`Subject`, xoay khóa `k1 → k2`, từ chối khóa yếu & token lỗi định dạng, giữ đơn điệu `PreviousPositionEstimate`. |
| **DVWR-P2** | [DvwrQpidComponentsTests.cs](../../tests/TixFlow.Api.Tests/Dvwr/DvwrQpidComponentsTests.cs) | 3 | **3/3 PASS** | <1–4 ms/ca | `LocalTicketQueue` ($O(\log n)$ insert/dequeue/expiry), `PeerSequenceTracker` loại bỏ gói cũ/trùng trên kênh non-FIFO, `QpidWeightTable` tính min loại trừ nhánh và lazy update. |
| **DVWR-P2** | [DvwrQpidProtocolTests.cs](../../tests/TixFlow.Api.Tests/Dvwr/DvwrQpidProtocolTests.cs) | 7 | **7/7 PASS** | <1–8 ms/ca | Mạng 1 / 3 / 5 / 8 node (40 vé): xả đúng thứ tự FIFO toàn cục từ node lá, 0 return message trên `DeleteMin`, chịu đảo thứ tự LIFO & ngẫu nhiên (`Update`/`DeleteMin` vượt `FindRoot`), chuyển Root khi Root hết hạn, giữ $\le 1$ Root sau **từng thông điệp** và đạt bất biến QPID Eq. 1 khi ổn định. |
| **DVWR-P3** | [DvwrTagEvictionTests.cs](../../tests/TixFlow.Api.Tests/Dvwr/DvwrTagEvictionTests.cs) | 7 | **7/7 PASS** | <1–5 ms/ca | `ActivePassRegistry`, trigger đồng bộ chỉ chạy tại QPID Root (bỏ qua an toàn khi 0 Root), cộng dồn 5 node xả đúng `min(queue, desired - active)`, tùy chọn tính vé đã xả chưa claim, chồng lấn 2 vòng TAG (`iteration` lớn hủy vòng cũ không xả đúp), node lá lỗi giữa vòng không deadlock vòng sau, `RunCleanup` & đổi `DesiredUserCount` động. |
| **DVWR-P4** | [DvwrSpanningTreeTests.cs](../../tests/TixFlow.Api.Tests/Dvwr/DvwrSpanningTreeTests.cs) | 4 | **4/4 PASS** | <1–23 ms/ca | `AddNode` thêm đúng 1 cạnh xác định & cân bằng bậc, `RemoveNode` nối lại 5 thành phần cô lập sau khi sập nút tâm thành cây khung hợp lệ, `ReconstructFromScratch` bất biến theo thứ tự đầu vào, `GetNextHopToward` tìm đúng hop ngắn nhất. |
| **DVWR-P4** | [DvwrSwimFaultDetectorTests.cs](../../tests/TixFlow.Api.Tests/Dvwr/DvwrSwimFaultDetectorTests.cs) | 3 | **3/3 PASS** | 1 ms/ca | Round-Robin phủ đủ $N-1$ peer trong đúng 1 chu kỳ (phát hiện có cận thời gian), ACK xóa probe khỏe mạnh, không ACK báo lỗi ngay tại mốc 200 ms (không delay suspicion), `SyncMembers` dọn probe thừa. |
| **DVWR-P4** | [DvwrMembershipProtocolTests.cs](../../tests/TixFlow.Api.Tests/Dvwr/DvwrMembershipProtocolTests.cs) | 4 | **4/4 PASS** | 4–33 ms/ca | Khởi tạo & join động 8 node thỏa đủ 3 bất biến Sec. 5.1; sập nút tâm (Node 1) phát hiện bởi SWIM kèm đảo thứ tự non-FIFO (`QpidUpdate` đến trước `TreeUpdate`) vẫn hồi phục & xả FIFO đúng; sập **QPID Root** cả khi hàng còn vé lẫn hàng trống (0 chu trình, bầu đúng Root mới / `NodeId` nhỏ nhất) + client re-queue giữ nguyên vị trí FIFO đầu hàng; xung đột đồng thời cùng `IterationNumber` (Add Node 6 + Remove Node 4) kích hoạt `ReconstructFromScratch` và hội tụ toàn cụm về 1 cây duy nhất. |
| **Hồi quy Baseline** | `WaitingRoomFairnessAndEstimatesTests` + `WaitingRoomDeterministicSimulationTests` | 33 | **33/33 PASS** | 3 s tổng | Không gây hồi quy cho thư viện `KendallTauFairness`, `WaitingRoomEstimates` và bộ DST nhánh baseline `RedisFifo`. |

---

## 3. Các Lỗi Biên (Edge Cases) Đã Phát hiện & Sửa triệt để nhờ Kiểm thử

1. **Flush `DeleteMin` sau `TransferRootTo` trên kênh Non-FIFO (`4a222d8`):** Khi `Update` đến trước `FindRoot` làm node trung gian trả ngược quyền Root về sender cũ, bản ghi `DeleteMin` đang đệm giữ `Sender` cũ bị đệm lại vô hạn. Đã sửa để `FlushPendingDeleteMins` chuyển tiếp với `Sender = SelfId`.
2. **Phân biệt `DeleteMin` burst nối tiếp với Non-FIFO overtake (`3957fcc`):** Khi TAG xả burst 3 vé liên tiếp trên cây 5 node, `DeleteMin` thứ 3 đến đúng sau khi Root vừa trả quyền có thể bị nhận nhầm là overtake. Đã bổ sung trường `QpidDeleteMinMessage.RequiredSequence` đối chiếu với `_lastFindRootIncoming[sender]` để phân biệt chính xác 100%.
3. **Sập Root khi toàn cụm rỗng & cập nhật đến sớm trước `TreeUpdate` (`2bf8d95`):** Đã xử lý stashing `_earlyNeighborUpdates` (Koopmans Mục 4.7.2) và căn chỉnh lại theo `lowestNodeId` / kích hoạt `TriggerFindRootAfterMembership` để đảm bảo 0 chu trình khi Root không phải `lowestNodeId` bị sập.

---

## 4. Phạm vi Chưa Chứng minh ở Báo cáo này (Mở cho `DVWR-P5` → `DVWR-P9`)

- Chưa chạy mô phỏng xác định 1ms-tick trên lưới **27 tổ hợp × 1.000 lượt lặp** để đo khoảng cách Kendall-Tau $\tau$ ở quy mô 100/500/2.500 user (hạng mục **`DVWR-P5`**).
- Chưa chạy đa tiến trình thực qua HTTP (`TixFlow.WaitingRoom.Node`, **`DVWR-P6`**) hay benchmark Rust (`DVWR-P8`) và đo tải k6 4 biến thể (`DVWR-P9`).
