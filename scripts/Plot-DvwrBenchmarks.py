"""Generate publication-grade vector SVG benchmark figures directly from DVWR raw CSVs (Python 3 stdlib)."""
from collections import defaultdict
import csv
from pathlib import Path
from statistics import mean

ROOT = Path(__file__).resolve().parents[1]
REPORTS = ROOT / "docs/reports"
FIGURES = ROOT / "docs/release/figures"
FIGURES.mkdir(parents=True, exist_ok=True)


def svg_header(width: int, height: int, title: str, subtitle: str) -> list[str]:
    return [
        f'<svg xmlns="http://www.w3.org/2000/svg" width="{width}" height="{height}" viewBox="0 0 {width} {height}" role="img" aria-label="{title}">',
        "  <style>",
        '    text { font-family: "Segoe UI", Arial, sans-serif; fill: #1e293b; }',
        "    .title { font-size: 18px; font-weight: 700; }",
        "    .subtitle { font-size: 12px; fill: #64748b; }",
        "    .axis { stroke: #cbd5e1; stroke-width: 1; }",
        "    .grid { stroke: #e2e8f0; stroke-width: 1; stroke-dasharray: 3,3; }",
        "    .label { font-size: 12px; font-weight: 600; }",
        "    .val { font-size: 12px; font-weight: 700; }",
        "    .tick { font-size: 11px; fill: #64748b; }",
        "    .note { font-size: 11px; fill: #475569; }",
        "  </style>",
        f'  <rect width="{width}" height="{height}" fill="#ffffff" rx="12"/>',
        f'  <text x="36" y="38" class="title">{title}</text>',
        f'  <text x="36" y="58" class="subtitle">{subtitle}</text>',
    ]


def plot_flashsale_hold_p50():
    by_variant = defaultdict(list)
    with (REPORTS / "dvwr-phase9-flashsale.csv").open(encoding="utf-8-sig") as f:
        for row in csv.DictReader(f):
            by_variant[row["Variant"]].append(float(row["HoldP50Ms"]))

    order = [
        ("Disabled", "Disabled (No WR)", "#94a3b8"),
        ("RedisFifo", "RedisFifo (Baseline)", "#f59e0b"),
        ("DistributedQpidStatic", "DistributedQpid (Static)", "#3b82f6"),
        ("DistributedQpidAi", "DistributedQpid + AI", "#ef5360"),
    ]
    values = [(label, mean(by_variant[key]), color) for key, label, color in order]
    max_val = max(v for _, v, _ in values) * 1.15
    w, h = 820, 400
    left, right, top, bottom = 72, 780, 86, 326
    chart_h = bottom - top

    lines = svg_header(
        w,
        h,
        "DVWR-P9 Flash Sale: Hold p50 Latency Across 4 Variants (3 Reps Each)",
        "5,000 joins / 1,000 buyers / 50 real tickets per run · 12 isolated Docker runs · oversold = 0 on 12/12 runs",
    )

    for step in range(5):
        v = (max_val / 4) * step
        y = bottom - (v / max_val) * chart_h
        lines.append(f'  <line x1="{left}" y1="{y:.1f}" x2="{right}" y2="{y:.1f}" class="grid"/>')
        lines.append(f'  <text x="{left - 10}" y="{y + 4:.1f}" text-anchor="end" class="tick">{v:.0f} ms</text>')
    lines.append(f'  <line x1="{left}" y1="{bottom}" x2="{right}" y2="{bottom}" class="axis"/>')

    slot = (right - left) / len(values)
    bar_w = 104
    base_disabled = values[0][1]
    for idx, (label, val, color) in enumerate(values):
        cx = left + slot * (idx + 0.5)
        bh = max(4.0, (val / max_val) * chart_h)
        bx = cx - bar_w / 2
        by = bottom - bh
        lines.append(f'  <rect x="{bx:.1f}" y="{by:.1f}" width="{bar_w}" height="{bh:.1f}" rx="8" fill="{color}"/>')
        ratio = "" if idx == 0 else f" ({base_disabled / val:.1f}x faster)"
        lines.append(f'  <text x="{cx:.1f}" y="{by - 8:.1f}" text-anchor="middle" class="val">{val:.2f} ms{ratio}</text>')
        lines.append(f'  <text x="{cx:.1f}" y="{bottom + 24}" text-anchor="middle" class="label">{label}</text>')

    lines.append('  <text x="36" y="382" class="note">Source: docs/reports/dvwr-phase9-flashsale.csv · Signed Pass strict Kendall-Tau = 0.000 on all DistributedQpid runs</text>')
    lines.append("</svg>")
    (FIGURES / "dvwr-flashsale-hold-p50.svg").write_text("\n".join(lines) + "\n", encoding="utf-8")


def plot_three_phase_fastpath():
    rows = {}
    with (REPORTS / "dvwr-phase9-three-phase.csv").open(encoding="utf-8-sig") as f:
        for row in csv.DictReader(f):
            rows[row["Variant"]] = row

    order = [
        ("Disabled", "Disabled (No WR)", "#94a3b8"),
        ("RedisFifo", "RedisFifo (0% Fast-Path)", "#f59e0b"),
        ("DistributedQpidStatic", "DVWR Static (0% Fast-Path)", "#3b82f6"),
        ("DistributedQpidAi", "DVWR + AI (100% Fast-Path)", "#10b981"),
    ]
    w, h = 840, 420
    left, right, top, bottom = 76, 800, 92, 336
    chart_h = bottom - top
    max_val = 2200.0

    lines = svg_header(
        w,
        h,
        "DVWR-P9 Three-Phase Workload: Low-Traffic Wait Friction (p50 vs p95)",
        "Phase 1 Low Traffic (2 joins/s) before Flash Surge · DVWR + AI grants 71/71 Fast-Path Passes (133x lower wait)",
    )
    lines.append('  <rect x="610" y="70" width="12" height="12" rx="3" fill="#334155"/><text x="628" y="80" class="tick">p50 wait (ms)</text>')
    lines.append('  <rect x="710" y="70" width="12" height="12" rx="3" fill="#cbd5e1"/><text x="728" y="80" class="tick">p95 wait (ms)</text>')

    for v in (0, 500, 1000, 1500, 2000):
        y = bottom - (v / max_val) * chart_h
        lines.append(f'  <line x1="{left}" y1="{y:.1f}" x2="{right}" y2="{y:.1f}" class="grid"/>')
        lines.append(f'  <text x="{left - 10}" y="{y + 4:.1f}" text-anchor="end" class="tick">{v} ms</text>')
    lines.append(f'  <line x1="{left}" y1="{bottom}" x2="{right}" y2="{bottom}" class="axis"/>')

    slot = (right - left) / len(order)
    bar_w = 46
    for idx, (key, label, color) in enumerate(order):
        r = rows[key]
        p50 = float(r["P1LowWaitP50Ms"])
        p95 = float(r["P1LowWaitP95Ms"])
        cx = left + slot * (idx + 0.5)
        h50 = max(4.0, (p50 / max_val) * chart_h)
        h95 = max(4.0, (p95 / max_val) * chart_h)
        lines.append(f'  <rect x="{cx - bar_w - 4:.1f}" y="{bottom - h50:.1f}" width="{bar_w}" height="{h50:.1f}" rx="6" fill="{color}"/>')
        lines.append(f'  <text x="{cx - bar_w / 2 - 4:.1f}" y="{bottom - h50 - 7:.1f}" text-anchor="middle" class="val">{p50:.0f}</text>')
        lines.append(f'  <rect x="{cx + 4:.1f}" y="{bottom - h95:.1f}" width="{bar_w}" height="{h95:.1f}" rx="6" fill="{color}" fill-opacity="0.45"/>')
        lines.append(f'  <text x="{cx + bar_w / 2 + 4:.1f}" y="{bottom - h95 - 7:.1f}" text-anchor="middle" class="tick">{p95:.0f}</text>')
        lines.append(f'  <text x="{cx:.1f}" y="{bottom + 24}" text-anchor="middle" class="label">{label}</text>')

    lines.append('  <text x="36" y="398" class="note">Source: docs/reports/dvwr-phase9-three-phase.csv · Phase 2 Surge Hold p50: DVWR+AI 39.97 ms vs Disabled 314.85 ms (7.9x faster), oversold = 0</text>')
    lines.append("</svg>")
    (FIGURES / "dvwr-three-phase-ai-fastpath.svg").write_text("\n".join(lines) + "\n", encoding="utf-8")


def plot_rust_vs_dotnet_scaling():
    grouped = defaultdict(list)
    with (REPORTS / "dvwr-rust-live-results.csv").open(encoding="utf-8-sig") as f:
        for row in csv.DictReader(f):
            grouped[(row["Target"], int(row["Nodes"]))].append(float(row["ThroughputUsersPerSec"]))

    koopmans = {3: 36.3, 8: 33.4, 16: 23.4}
    node_counts = [3, 8, 16]
    series = [
        ("Koopmans (2024, 2 vCPU)", [koopmans[n] for n in node_counts], "#94a3b8"),
        ("Rust Re-run (zegevlier)", [mean(grouped[("rust-direct", n)]) for n in node_counts], "#f97316"),
        ("TixFlow DVWR (.NET 8)", [mean(grouped[("tixflow-node", n)]) for n in node_counts], "#ef5360"),
    ]
    w, h = 820, 400
    left, right, top, bottom = 72, 780, 96, 326
    chart_h = bottom - top
    max_val = 55.0

    lines = svg_header(
        w,
        h,
        "DVWR-P8 Cross-Implementation Live Scaling: 3 / 8 / 16 Nodes (5,000 Users)",
        "Mean throughput (users/s) across 3 runs per configuration · 18/18 live runs with 0 errors and strict Kendall-Tau = 0.000",
    )
    lx = 36
    for name, _, color in series:
        lines.append(f'  <rect x="{lx}" y="70" width="12" height="12" rx="3" fill="{color}"/>')
        lines.append(f'  <text x="{lx + 18}" y="80" class="tick">{name}</text>')
        lx += 220

    for v in (0, 10, 20, 30, 40, 50):
        y = bottom - (v / max_val) * chart_h
        lines.append(f'  <line x1="{left}" y1="{y:.1f}" x2="{right}" y2="{y:.1f}" class="grid"/>')
        lines.append(f'  <text x="{left - 10}" y="{y + 4:.1f}" text-anchor="end" class="tick">{v} u/s</text>')
    lines.append(f'  <line x1="{left}" y1="{bottom}" x2="{right}" y2="{bottom}" class="axis"/>')

    slot = (right - left) / len(node_counts)
    bar_w = 48
    for g_idx, n in enumerate(node_counts):
        cx = left + slot * (g_idx + 0.5)
        start_x = cx - (len(series) * bar_w + (len(series) - 1) * 8) / 2
        for s_idx, (_, vals, color) in enumerate(series):
            val = vals[g_idx]
            bh = (val / max_val) * chart_h
            bx = start_x + s_idx * (bar_w + 8)
            by = bottom - bh
            lines.append(f'  <rect x="{bx:.1f}" y="{by:.1f}" width="{bar_w}" height="{bh:.1f}" rx="6" fill="{color}"/>')
            lines.append(f'  <text x="{bx + bar_w / 2:.1f}" y="{by - 6:.1f}" text-anchor="middle" class="val">{val:.1f}</text>')
        lines.append(f'  <text x="{cx:.1f}" y="{bottom + 24}" text-anchor="middle" class="label">{n} Nodes</text>')

    lines.append('  <text x="36" y="382" class="note">Source: docs/reports/dvwr-rust-live-results.csv &amp; Koopmans (2024) Table 6.2 · 500 max concurrent users</text>')
    lines.append("</svg>")
    (FIGURES / "dvwr-rust-vs-dotnet-scaling.svg").write_text("\n".join(lines) + "\n", encoding="utf-8")


if __name__ == "__main__":
    plot_flashsale_hold_p50()
    plot_three_phase_fastpath()
    plot_rust_vs_dotnet_scaling()
    print("Generated 3 DVWR SVG benchmark figures in", FIGURES)
