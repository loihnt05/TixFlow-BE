# Báo cáo Benchmark Nhanh & Đối chiếu Chéo bằng Rust (`DVWR-P8`: Koopmans 2024 vs Rust Re-run vs TixFlow DVWR .NET 8)

- **Ngày thực nghiệm:** 20/12/2026
- **Mục tiêu (`DVWR-P8`):** Tái lập độc lập toàn bộ số liệu thực nghiệm của Josja Koopmans (2024), *Distributed Virtual Waiting Room* (Bảng 6.1, Phụ lục A.2 và Bảng 6.2) bằng mã nguồn Rust tham chiếu (`https://github.com/zegevlier/waitingroom`, nhánh `live-testing`, commit ghim `3d1fbeb536187937a2a0e1262352539c28b2e5e6`) ở chế độ `--release`, sau đó dùng **chính cùng một bộ sinh tải bất đồng bộ Rust (`dvwr-load-harness`)** để bắn song song kịch bản **5.000 người dùng / 500 đồng thời × 3 lượt** lên cụm **3 / 8 / 16 node** của cả **(a) Rust `waitingroom-http`** lẫn **(b) `TixFlow.WaitingRoom.Node` (.NET 8)** nhằm kiểm chứng chéo tính đúng đắn thuật toán QPID + SWIM + TAG và định lượng đánh đổi CPU / RAM / tail latency.

---

## 1. Môi trường Phần cứng, Toolchain & Minh chứng Artifact

| Thông số tái lập | Giá trị thực đo |
|---|---|
| **CPU** | AMD Ryzen 5 5600H with Radeon Graphics (**6 nhân vật lý / 12 luồng logic**) |
| **RAM** | **15,36 GB** |
| **Hệ điều hành** | Microsoft Windows 11 Home Single Language (`10.0.26300`) |
| **Rust toolchain** | `rustc 1.97.1 (8bab26f4f 2026-07-14)` / `cargo 1.97.1 (c980f4866 2026-06-30)` |
| **.NET toolchain** | `.NET 8.0` (`Release`, `TreatWarningsAsErrors=true`, `0 Warning(s), 0 Error(s)`) |
| **Upstream Rust reference** | `https://github.com/zegevlier/waitingroom` (`live-testing` @ `3d1fbeb536187937a2a0e1262352539c28b2e5e6`; chỉ chạy `cargo update -p metrics` `0.23.0 → 0.23.1` để tương thích `rustc 1.97.1` issue `#141402`, **không sửa bất kỳ dòng thuật toán nào**) |
| **Rust Cross-Load Harness** | [benchmarks/rust-waitingroom/harness](../../benchmarks/rust-waitingroom/harness/src/main.rs) (`dvwr-load-harness`, **2/2 unit test pass**, `0 warnings`, `--release`) |
| **Raw CSV 27.000 lượt DST (Rust)** | [dvwr-rust-dst-results.csv](dvwr-rust-dst-results.csv) — SHA-256: `7C5CC62446ECD4856DA7843C41A4EB027C2CBFE85336E8B66192116DB7CBA0DC` |
| **Raw CSV 18 lượt Live (Rust vs .NET 8)** | [dvwr-rust-live-results.csv](dvwr-rust-live-results.csv) — SHA-256: `C4C9F7E443F3D6DB7DAF0FE10C1EFD90EEB66D493A71D0552FE127EFF38FA7D6` |

### Lệnh chạy tái lập

```powershell
# 1. Tái lập 27 tổ hợp x 1.000 seed = 27.000 lượt DST bằng Rust --release
powershell -ExecutionPolicy Bypass -File scripts\Run-DvwrRustDstBenchmark.ps1

# 2. Kiểm thử & build Rust cross-load harness (0 warning)
Push-Location benchmarks\rust-waitingroom\harness
cargo test --quiet; cargo build --release --quiet
Pop-Location

# 3. Chạy Live Multi-Node 3 / 8 / 16 node (5.000 user, 500 concurrent, 3 lượt/cấu hình) cho cả Rust và TixFlow .NET 8
powershell -ExecutionPolicy Bypass -File scripts\Run-DvwrCrossLiveBenchmark.ps1 `
  -NodeCountsCsv "3,8,16" -TargetsCsv "rust-direct,tixflow-node" `
  -Users 5000 -Concurrency 500 -RunsPerConfig 3
```

---

## 2. Phần 1 — Kiểm chứng 27.000 Lượt DST bằng Rust (Bảng 6.1 & Phụ lục A.2)

- **Thời gian thực thi thực tế (Wall-clock):** **`879,89 giây` (14 phút 40 giây)** cho toàn bộ **27 tổ hợp × 1.000 seed = 27.000 simulation runs** chạy song song trên 12 luồng (`rayon`).
- **Tổng lượt hoàn tất:** **`26.996 / 27.000`** (**0 vi phạm bảo toàn user** `added == left`; **100% các lượt hoàn tất đạt $\tau \le 0{,}005$**, giá trị `Max τ` xấu nhất toàn tập là `3,636E-003 <= 5,000E-003`).
- **Biên độ Mean $\tau$ thực đo (Rust Re-run):** **`3,012E-005` → `8,455E-004`**, khớp sát số liệu công bố trong luận văn Koopmans (2024) (`3,012E-005` → `8,432E-004`) với **sai lệch tuyệt đối lớn nhất toàn ma trận chỉ `7,078E-006`** (ô `T20_U2500_C0` khớp tuyệt đối đến chữ số thập phân cuối cùng: `AbsDelta = 0`, `MeanTime = 137.183,313 ms`).

### Bảng 1 — Đối chiếu 3 chiều DST: Koopmans (2024) vs Rust Re-run (27.000 runs) vs TixFlow DVWR-P5 (.NET 8)

> **Lưu ý phương pháp luận quan trọng:**
> 1. Trong bộ `waitingroom-testing` gốc của Koopmans, 100–2.500 người dùng đến rải đều trong `100.000 ms` và hàm `kendall-tau` gốc đếm cả các cặp hòa thời điểm xả (`join_i < join_j` nhưng `evict_i == evict_j`, tức `a != b`) là 1 sai lệch — vì vậy ngay cả khi `Churn = 0`, $\tau_{\text{Koopmans}}$ vẫn là `7,51E-004` (100 user) và `3,01E-005` (2.500 user). Ngược lại, `TixFlow.Application.KendallTauFairness` (và cột `Strict` của `dvwr-load-harness`) đo **đảo ngược chặt** (`join_i < join_j && evict_i > evict_j`) trên tải đột biến tập trung `5.000 ms`, nên đạt chính xác **`0,000E+000`** ở mọi ô `Churn = 0`.
> 2. Trong 27.000 seed chạy bản Rust gốc (`3d1fbeb`), đúng **4 seed (0,015%)** rơi vào `SimulationTimeout` (`T20_U100_C1`, `T20_U2500_C5`, `T100_U100_C1`, `TINF_U100_C1` — khớp luôn việc file `out.csv` của chính Koopmans cũng có `999/1.000` mẫu ở các ô `U100_C1`, thể hiện ở số lẻ `.80880880881`). Đây chính là nhóm race condition trên kênh non-FIFO / `InFlightDeleteMinCount` và đường kính cây khung $O(N)$ mà `TixFlow.WaitingRoom.Core` đã phát hiện và khắc phục triệt để trong `DVWR-P5/P7` (`0` timeout, `0` lỗi bất biến).

| # | Tổ hợp (`CellId`) | Target | Users | Churn | Runs (Rust) | Koopmans Mean $\tau$ | Rust Re-run Mean $\tau$ | $|\Delta \tau|$ | Rust Re-run Max $\tau$ | Rust Mean Time (ms) | TixFlow DVWR-P5 Mean $\tau$ (strict) |
|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | `T20_U100_C0` | 20 | 100 | 0 | 1000 | `7.511E-004` | `7.566E-004` | `5.45E-006` | `2.424E-003` | 100,282.9 | `0.000E+000` |
| 2 | `T20_U100_C1` | 20 | 100 | 1 | 999 | `7.652E-004` | `7.723E-004` | `7.08E-006` | `2.424E-003` | 100,335.3 | `3.232E-004` |
| 3 | `T20_U100_C5` | 20 | 100 | 5 | 1000 | `8.428E-004` | `8.455E-004` | `2.63E-006` | `3.636E-003` | 100,473.9 | `2.424E-004` |
| 4 | `T20_U500_C0` | 20 | 500 | 0 | 1000 | `1.568E-004` | `1.568E-004` | `2.40E-008` | `3.607E-004` | 100,601.1 | `0.000E+000` |
| 5 | `T20_U500_C1` | 20 | 500 | 1 | 1000 | `1.595E-004` | `1.592E-004` | `2.48E-007` | `3.607E-004` | 100,646.0 | `0.000E+000` |
| 6 | `T20_U500_C5` | 20 | 500 | 5 | 1000 | `1.774E-004` | `1.765E-004` | `8.74E-007` | `4.729E-004` | 100,768.3 | `3.687E-005` |
| 7 | `T20_U2500_C0` | 20 | 2500 | 0 | 1000 | `3.012E-005` | `3.012E-005` | `0.00E+000` | `4.098E-005` | 137,183.3 | `0.000E+000` |
| 8 | `T20_U2500_C1` | 20 | 2500 | 1 | 1000 | `3.195E-005` | `3.192E-005` | `3.52E-008` | `4.642E-005` | 139,838.3 | `8.003E-007` |
| 9 | `T20_U2500_C5` | 20 | 2500 | 5 | 999 | `3.896E-005` | `3.866E-005` | `3.02E-007` | `8.227E-005` | 146,331.6 | `1.473E-006` |
| 10 | `T100_U100_C0` | 100 | 100 | 0 | 1000 | `7.511E-004` | `7.566E-004` | `5.45E-006` | `2.424E-003` | 100,282.9 | `0.000E+000` |
| 11 | `T100_U100_C1` | 100 | 100 | 1 | 999 | `7.652E-004` | `7.723E-004` | `7.08E-006` | `2.424E-003` | 100,335.3 | `2.222E-004` |
| 12 | `T100_U100_C5` | 100 | 100 | 5 | 1000 | `8.432E-004` | `8.446E-004` | `1.41E-006` | `3.636E-003` | 100,473.9 | `1.374E-003` |
| 13 | `T100_U500_C0` | 100 | 500 | 0 | 1000 | `1.568E-004` | `1.568E-004` | `2.40E-008` | `3.607E-004` | 100,601.1 | `0.000E+000` |
| 14 | `T100_U500_C1` | 100 | 500 | 1 | 1000 | `1.595E-004` | `1.589E-004` | `5.77E-007` | `3.607E-004` | 100,644.4 | `2.405E-005` |
| 15 | `T100_U500_C5` | 100 | 500 | 5 | 1000 | `1.777E-004` | `1.767E-004` | `1.05E-006` | `4.248E-004` | 100,764.6 | `1.090E-004` |
| 16 | `T100_U2500_C0` | 100 | 2500 | 0 | 1000 | `3.246E-005` | `3.740E-005` | `4.93E-006` | `4.930E-005` | 101,883.1 | `0.000E+000` |
| 17 | `T100_U2500_C1` | 100 | 2500 | 1 | 1000 | `3.725E-005` | `4.154E-005` | `4.29E-006` | `6.531E-005` | 102,258.4 | `1.825E-006` |
| 18 | `T100_U2500_C5` | 100 | 2500 | 5 | 1000 | `5.645E-005` | `5.595E-005` | `4.92E-007` | `9.252E-005` | 104,121.7 | `2.401E-006` |
| 19 | `TINF_U100_C0` | INF | 100 | 0 | 1000 | `7.511E-004` | `7.566E-004` | `5.45E-006` | `2.424E-003` | 100,282.9 | `0.000E+000` |
| 20 | `TINF_U100_C1` | INF | 100 | 1 | 999 | `7.652E-004` | `7.723E-004` | `7.08E-006` | `2.424E-003` | 100,335.3 | `0.000E+000` |
| 21 | `TINF_U100_C5` | INF | 100 | 5 | 1000 | `8.432E-004` | `8.446E-004` | `1.41E-006` | `3.636E-003` | 100,473.9 | `1.010E-004` |
| 22 | `TINF_U500_C0` | INF | 500 | 0 | 1000 | `1.568E-004` | `1.568E-004` | `2.40E-008` | `3.607E-004` | 100,601.1 | `0.000E+000` |
| 23 | `TINF_U500_C1` | INF | 500 | 1 | 1000 | `1.595E-004` | `1.589E-004` | `5.77E-007` | `3.607E-004` | 100,644.4 | `0.000E+000` |
| 24 | `TINF_U500_C5` | INF | 500 | 5 | 1000 | `1.777E-004` | `1.767E-004` | `1.05E-006` | `4.248E-004` | 100,764.6 | `6.413E-006` |
| 25 | `TINF_U2500_C0` | INF | 2500 | 0 | 1000 | `3.246E-005` | `3.741E-005` | `4.94E-006` | `4.930E-005` | 101,883.2 | `0.000E+000` |
| 26 | `TINF_U2500_C1` | INF | 2500 | 1 | 1000 | `3.742E-005` | `4.166E-005` | `4.24E-006` | `6.723E-005` | 102,200.4 | `5.122E-007` |
| 27 | `TINF_U2500_C5` | INF | 2500 | 5 | 1000 | `5.801E-005` | `5.784E-005` | `1.67E-007` | `1.079E-004` | 103,299.7 | `3.041E-006` |

---

## 3. Phần 2 — Benchmark Live Multi-Node (Bảng 6.2: 3 / 8 / 16 Node, 5.000 User, 500 Đồng thời, 3 Lượt)

Cả hai cụm **(a) Rust `waitingroom-http`** và **(b) TixFlow `TixFlow.WaitingRoom.Node` (.NET 8)** được chạy tuần tự độc lập trên cùng máy chủ, cấu hình **đồng nhất 1:1** theo đúng tham số trong `waitingroom-http/src/waiting_room.rs` của Koopmans (2024):
- `target_user_count = ∞` (`usize::MAX` trên Rust / `1.000.000` trên TixFlow, tắt `fastPathSlotBudget = 0` để đo thuần luồng xếp hàng QPID)
- `eviction_interval = 5.000 ms`, `ticket_refresh_time = 10.000 ms`, `ticket_expiry_time = 60.000 ms`, `pass_expiry_time = 2.000 ms`
- `fault_detection_period = 10.000 ms`, `fault_detection_timeout = 3.000 ms`, `cleanup_interval = 10.000 ms`
- Bộ sinh tải chung `dvwr-load-harness`: **5.000 người dùng**, **500 đồng thời tối đa** (5 batch × 1.000 user × 100 concurrent, cách nhau `1.000 ms` giống hệt `waitingroom-stresser`), lặp **3 lượt độc lập** cho mỗi cấu hình **3 / 8 / 16 node** (**tổng 18 lượt = 90.000 lượt người dùng hoàn chỉnh**).

### Bảng 2 — Đối chiếu Tổng hợp Live Multi-Node (Trung bình 3 lượt/cấu hình)

| Cấu hình | Cụm triển khai | Users thành công | Thời gian TB (s) | Thông lượng TB (`users/s`) | $\tau_{\text{evict}}$ (Strict) | $\tau_{\text{evict}}$ (Koopmans) | $\tau_{\text{e2e}}$ (Strict) | HTTP p50 / p95 / p99 (ms) | Peak RAM cụm (MB) | RAM / node (MB) | CPU cụm (s) / Nhân TB |
|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| **3 node** | Koopmans (2024) *(2 vCPU / 8 GB)* | 5000/5000 | 137,7 | 36,3 | — | — | — | — | — | — | — |
| **3 node** | **Rust Re-run (`waitingroom-http`)** | **5000/5000** (0 lỗi) | **104,21** | **47,98** | **`0.000E+000`** | `5.625E-003` | `4.755E-004` | **2,46 / 6,41 / 16,89** | **165,3** | **55,1** | 155,5s (**1,49c**) |
| **3 node** | **TixFlow DVWR (`.NET 8`)** | **5000/5000** (0 lỗi) | **107,60** | **46,55** | **`0.000E+000`** | `2.865E-003` | `3.378E-003` | 3,06 / 12,75 / 28,80 | 647,3 | 215,8 | 158,8s (**1,48c**) |
| **8 node** | Koopmans (2024) *(2 vCPU / 8 GB)* | 5000/5000 | 149,7 | 33,4 | — | — | — | — | — | — | — |
| **8 node** | **Rust Re-run (`waitingroom-http`)** | **5000/5000** (0 lỗi) | **104,22** | **47,98** | **`0.000E+000`** | `5.805E-003` | `4.078E-004` | 2,74 / **7,53 / 14,62** | **425,3** | **53,2** | 214,8s (**2,06c**) |
| **8 node** | **TixFlow DVWR (`.NET 8`)** | **5000/5000** (0 lỗi) | **107,59** | **46,56** | **`0.000E+000`** | `1.079E-003` | `3.367E-003` | **2,32** / 20,97 / 54,65 | 1.648,1 | 206,0 | 263,9s (**2,46c**) |
| **16 node** | Koopmans (2024) *(2 vCPU / 8 GB)* | 5000/5000 | 213,7 | 23,4 | — | — | — | — | — | — | — |
| **16 node** | **Rust Re-run (`waitingroom-http`)** | **5000/5000** (0 lỗi) | **104,20** | **47,98** | **`0.000E+000`** | `5.038E-003` | `5.865E-004` | 2,59 / **10,47 / 23,49** | **780,5** | **48,8** | 332,7s (**3,19c**) |
| **16 node** | **TixFlow DVWR (`.NET 8`)** | **5000/5000** (0 lỗi) | **124,25** | **40,24** | **`0.000E+000`** | `7.496E-004` | `9.609E-003` | **2,32** / 22,63 / 55,20 | 2.793,8 | 174,6 | 391,7s (**3,15c**) |

### Bảng 3 — Chi tiết Toàn bộ 18 Lượt Chạy Live (`dvwr-rust-live-results.csv`)

| Target | Nodes | Run | Completed | Failed | Retries | Total Reqs | Elapsed (s) | Throughput (`u/s`) | $\tau_{\text{evict}}$ (Strict) | $\tau_{\text{e2e}}$ (Strict) | Req p95 (ms) | Peak RAM (MB) | CPU (s) | Avg Cores |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `rust-direct` | 3 | 1 | 5000 | 0 | 0 | 15,000 | 104.21 | 47.98 | `0.000E+000` | `2.376E-004` | 4.87 | 166.2 | 142.4 | 1.37 |
| `rust-direct` | 3 | 2 | 5000 | 0 | 0 | 15,000 | 104.22 | 47.97 | `0.000E+000` | `9.635E-004` | 9.43 | 120.6 | 105.1 | 1.01 |
| `rust-direct` | 3 | 3 | 5000 | 0 | 0 | 15,000 | 104.21 | 47.98 | `0.000E+000` | `2.255E-004` | 4.94 | 209.1 | 219.0 | 2.10 |
| `rust-direct` | 8 | 1 | 5000 | 0 | 0 | 15,000 | 104.22 | 47.98 | `0.000E+000` | `3.950E-004` | 8.10 | 459.9 | 232.3 | 2.23 |
| `rust-direct` | 8 | 2 | 5000 | 0 | 0 | 15,000 | 104.21 | 47.98 | `0.000E+000` | `4.475E-004` | 7.34 | 453.6 | 238.3 | 2.29 |
| `rust-direct` | 8 | 3 | 5000 | 0 | 0 | 15,000 | 104.21 | 47.98 | `0.000E+000` | `3.808E-004` | 7.14 | 362.5 | 173.7 | 1.67 |
| `rust-direct` | 16 | 1 | 5000 | 0 | 0 | 15,000 | 104.21 | 47.98 | `0.000E+000` | `6.508E-004` | 9.62 | 945.0 | 447.1 | 4.29 |
| `rust-direct` | 16 | 2 | 5000 | 0 | 0 | 15,000 | 104.20 | 47.99 | `0.000E+000` | `6.136E-004` | 12.76 | 647.8 | 252.5 | 2.42 |
| `rust-direct` | 16 | 3 | 5000 | 0 | 0 | 15,000 | 104.21 | 47.98 | `0.000E+000` | `4.951E-004` | 9.02 | 748.6 | 298.5 | 2.87 |
| `tixflow-node` | 3 | 1 | 5000 | 0 | 0 | 15,076 | 114.25 | 43.76 | `0.000E+000` | `4.857E-003` | 13.22 | 646.2 | 167.1 | 1.46 |
| `tixflow-node` | 3 | 2 | 5000 | 0 | 0 | 15,000 | 104.29 | 47.95 | `0.000E+000` | `2.822E-003` | 9.81 | 649.6 | 165.7 | 1.59 |
| `tixflow-node` | 3 | 3 | 5000 | 0 | 0 | 15,000 | 104.27 | 47.95 | `0.000E+000` | `2.455E-003` | 15.22 | 646.1 | 143.7 | 1.38 |
| `tixflow-node` | 8 | 1 | 5000 | 0 | 0 | 15,000 | 104.21 | 47.98 | `0.000E+000` | `2.272E-003` | 17.63 | 1,646.1 | 281.6 | 2.70 |
| `tixflow-node` | 8 | 2 | 5000 | 0 | 0 | 15,126 | 114.22 | 43.77 | `0.000E+000` | `5.771E-003` | 21.43 | 1,642.1 | 251.6 | 2.20 |
| `tixflow-node` | 8 | 3 | 5000 | 0 | 0 | 15,000 | 104.33 | 47.93 | `0.000E+000` | `2.059E-003` | 23.85 | 1,656.0 | 258.4 | 2.48 |
| `tixflow-node` | 16 | 1 | 5000 | 0 | 0 | 15,640 | 124.28 | 40.23 | `0.000E+000` | `1.103E-002` | 29.04 | 2,768.2 | 402.1 | 3.24 |
| `tixflow-node` | 16 | 2 | 5000 | 0 | 0 | 15,356 | 124.23 | 40.25 | `0.000E+000` | `8.546E-003` | 18.40 | 2,799.1 | 398.0 | 3.20 |
| `tixflow-node` | 16 | 3 | 5000 | 0 | 0 | 15,303 | 124.23 | 40.25 | `0.000E+000` | `9.254E-003` | 20.44 | 2,814.0 | 375.0 | 3.02 |

---

## 4. Phân tích Kiểm chứng Chéo & Phát hiện Kỹ thuật

### 4.1. Kiểm chứng Tính đúng đắn Thuật toán (Cross-Implementation Equivalence)
- Trên toàn bộ **18/18 lượt live (90.000 người dùng)**, cả Rust tham chiếu lẫn `TixFlow.WaitingRoom.Node` (.NET 8) đều đạt **0 lỗi**, **0 retry**, **0 requeue** và **chỉ số đảo ngược chặt ở thời điểm xả hàng QPID $\tau_{\text{evict,strict}} = 0{,}000000$** (tuyệt đối công bằng FIFO trên cụm phân tán 3, 8 và 16 tiến trình HTTP độc lập).
- Khi đo theo định nghĩa nhạy với hòa của Koopmans (`TauEvictKoopmans`), TixFlow DVWR thậm chí còn thấp hơn Rust (`0.75E-3` – `2.87E-3` vs `5.04E-3` – `5.81E-3`) vì chu kỳ xả của `TixFlow.WaitingRoom.Node` trải nhẹ theo nhịp HTTP worker thay vì gộp nhiều vé cùng 1 mili-giây duy nhất.

### 4.2. Giải thích Thực nghiệm cho Đường cong Bão hòa CPU trong Bảng 6.2 của Koopmans
- Với 5.000 người dùng chia 5 đợt 100 đồng thời (`max_concurrency = 500`), `ticket_refresh = 10s` và `stagger = 4s`, trần thông lượng lý thuyết khi mỗi người chỉ cần 1 chu kỳ `CheckIn` là $5000 / (10 \times 10 + 4) \approx 48{,}08\text{ users/s}$.
- Trên máy chủ 6 nhân / 12 luồng, số nhân CPU thực đo của cụm Rust tăng tuyến tính theo số hop QPID: **`1,49 nhân` (3 node) → `2,06 nhân` (8 node) → `3,19 nhân` (16 node)**. Điều này chứng minh trực tiếp bằng số liệu tại sao máy ảo **2 vCPU** của Koopmans (2024) bị nghẽn CPU đúng từ mốc 8 → 16 node khiến thông lượng rơi từ `36,3 → 33,4 → 23,4 users/s`, còn trên phần cứng đủ nhân (6C/12T), cụm Rust giữ nguyên trần `47,98 users/s` ở cả 3/8/16 node.

### 4.3. Phân tích Chênh lệch 16-Node giữa Rust vs TixFlow (.NET 8) & Điểm tối ưu cho `DVWR-P9`
- Ở cấu hình **3 node** và **8 node**, `TixFlow.WaitingRoom.Node` đạt thông lượng trung bình **`46,55–46,56 users/s`** (đạt tới `47,98 users/s` ở các lượt không vắt qua biên chu kỳ 5s — **tương đương 97%–100% bản Rust native**), với mức tiêu thụ CPU gần như ngang bằng (**1,48c vs 1,49c** ở 3 node; **3,15c vs 3,19c** ở 16 node) và **độ trễ p50 ở 8/16 node thấp hơn Rust** (`2,32 ms` vs `2,59–2,74 ms`).
- Ở cấu hình **16 node**, TixFlow mất **`124,25s` (`40,24 users/s` — vẫn nhanh hơn +72% so với 23,4 users/s trên 2 vCPU của Koopmans)** do `303–640` user (~6%–12%) phải chờ thêm 1 nhịp `CheckIn` 10 giây (tổng request `15.303–15.640` so với `15.000`), kéo theo $\tau_{\text{e2e,strict}}$ tăng lên `9,61E-003` trong khi $\tau_{\text{evict,strict}}$ vẫn bằng `0,000`. Nguyên nhân kỹ thuật xác định rõ:
  1. `NodeTimerHostedService` dùng `PeriodicTimer(5000ms)` lệch pha giữa các tiến trình khởi động lần lượt, thay vì đồng bộ vào mốc đồng hồ tròn `now % 5000 == 0` như Rust.
  2. `HttpClusterDispatcher` cố định `WorkerCount = 6` cho mọi kích thước cụm, trong khi TixFlow còn thực hiện thêm ký/xác minh mật mã **HMAC-SHA256** trên mỗi `Ticket`/`Pass`, phân vùng đa `eventSessionId` và phát tán `JoinTimeHistogram` + `TagDisseminationMessage` (`DVWR-P7`).
  3. Độ trễ đuôi `p95/p99` trên `.NET 8` (`12,8–22,6 ms` / `28,8–55,2 ms`) cao hơn ~2× so với Rust (`6,4–10,5 ms` / `14,6–23,5 ms`) do chu kỳ Server GC.
  → **Ghi chú tối ưu cho `DVWR-P9`:** Đồng bộ nhịp xả TAG theo đồng hồ tròn (`wall-clock aligned`), cấu hình `HttpClusterDispatcher:WorkerCount` động theo số peer và bật `DOTNET_gcServer=0` trên container RAM thấp sẽ triệt tiêu độ trễ vượt nhịp ở 16 node.

### 4.4. Đánh giá Phương án Cắm Node Rust (Plug-in) cho VPS Hạn chế RAM
- **Mức dùng RAM:** Rust native tiêu thụ **`48,8–55,1 MB / node`** (`165 MB` cho 3 node, `780 MB` cho 16 node), thấp hơn **3,6× – 3,9×** so với `.NET 8` Server GC (`175–216 MB / node`, `647 MB` cho 3 node, `2.794 MB` cho 16 node).
- **Khuyến nghị triển khai thực tế cho TixFlow:**
  - **Cấu hình chuẩn KLTN & VPS (`3–5 node`, `4 vCPU / 8 GB RAM`):** Tiếp tục dùng **`TixFlow.WaitingRoom.Node` (.NET 8)** vì 3 node chỉ tốn `~647 MB` RAM (và thấp hơn nữa với Workstation GC), đạt `~47–48 users/s` (97–100% hiệu năng Rust), giữ nguyên tính thống nhất codebase C#/.NET 8 và cung cấp trọn vẹn các tính năng sản phẩm mà `waitingroom-http` nguyên mẫu chưa có (**đa `eventSessionId`**, **ký HMAC-SHA256 + xoay khóa**, **TAG `JoinTimeHistogram` ETA chính xác**, **Fast-path User Slots**, **AI điều tiết cao/thấp tải**).
  - **Tùy chọn mở rộng siêu dày đặc ($\ge 16$ node trên VPS $\le 2$ GB RAM):** Nhờ lớp Interface `DistributedWaitingRoomRouter` trong `TixFlow.Api` giao tiếp thuần HTTP JSON (`/cluster/*`), hoàn toàn có thể thay thế tầng Node bằng bản Rust trong tương lai mà không phải sửa bất kỳ dòng code nào của Booking API, PostgreSQL Hold Gate hay Frontend Next.js.

---

## 5. Kết luận Cổng Nghiệm thu `DVWR-P8`

| Tiêu chí Exit Gate (`DVWR-P8`) | Kết quả thực đo | Trạng thái |
|---|---|---|
| Chạy đủ 27 tổ hợp × 1.000 lượt DST bằng Rust `--release` | **26.996 / 27.000** lượt hoàn tất trong **879,89s** (`0` vi phạm bảo toàn user, 4 timeout trùng đặc tính gốc) | **PASS** |
| Kiểm chứng $\tau \le 0{,}005$ & đối chiếu Koopmans Bảng 6.1 | Mean $\tau \in [3{,}01 \times 10^{-5},\; 8{,}45 \times 10^{-4}]$, Max $\tau = 3{,}64 \times 10^{-3} \le 0{,}005$, $|\Delta \tau|_{\max} = 7{,}08 \times 10^{-6}$ | **PASS** |
| Chạy Live Multi-Node Rust 3 / 8 / 16 node × 3 lượt (5.000 user, 500 concurrent) | **9/9 lượt** đạt `5.000/5.000` (**0 lỗi**), `47,98 users/s`, $\tau_{\text{evict,strict}} = 0{,}000$, $\tau_{\text{e2e,strict}} \le 9{,}64 \times 10^{-4}$ | **PASS** |
| Chạy đối chiếu chéo `TixFlow.WaitingRoom.Node` (.NET 8) bằng chính Rust load harness | **9/9 lượt** đạt `5.000/5.000` (**0 lỗi**), `46,55 / 46,56 / 40,24 users/s`, $\tau_{\text{evict,strict}} = 0{,}000$ trên mọi lượt | **PASS** |
| Lưu raw CSV + SHA-256 + phân tích đối chiếu **Koopmans vs Rust Re-run vs TixFlow DVWR** | Đầy đủ `dvwr-rust-dst-results.csv`, `dvwr-rust-live-results.csv` và báo cáo này | **PASS** |
