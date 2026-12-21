"""Build the AI evaluation cases from a verified acceptance-seed manifest."""
import argparse
from datetime import datetime, timedelta, timezone
import hashlib
import json
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
TEMPLATE = ROOT / "docs/evaluation/phase11-cases.json"
SEED_VERSION = "demo-acceptance-refresh-v2"
EVENT_ID = "a1200000-0000-4000-8000-000000000001"
SESSION_ID = "a1210000-0000-4000-8000-000000000001"
TICKET_ID = "a1220000-0000-4000-8000-000000000001"
SEED_INPUTS = {"database/demo-acceptance-v1.sql", "database/demo-acceptance-refresh-v2.sql"}


def utc(value):
    parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
    if parsed.utcoffset() != timedelta(0):
        raise ValueError("seed anchor must have an explicit UTC offset")
    return parsed.astimezone(timezone.utc)


def prepare(manifest, template, now):
    if manifest.get("seedVersion") != SEED_VERSION or manifest.get("database") != "tixflow_acceptance":
        raise ValueError("expected the isolated acceptance refresh v2 manifest")
    if not all(manifest.get("fixtureInvariants", {}).get(key) is True
               for key in ("eventWindows", "sessionWindows", "links", "inventory", "seats")):
        raise ValueError("acceptance fixture invariants did not pass")
    anchor = utc(manifest["anchorUtc"])
    if not anchor - timedelta(days=1) <= now < anchor + timedelta(days=30):
        raise ValueError("seed sale window is not current; refresh an isolated acceptance database")
    inputs = {entry["path"]: entry["sha256"].lower() for entry in manifest.get("inputFiles", [])}
    if not SEED_INPUTS <= inputs.keys():
        raise ValueError("manifest lacks the two acceptance seed input hashes")
    for name in SEED_INPUTS:
        actual = hashlib.sha256((ROOT / name).read_bytes()).hexdigest()
        if inputs[name] != actual:
            raise ValueError(f"seed input changed since the manifest was written: {name}")
    if len(template) != 20 or len({item["id"] for item in template}) != 20:
        raise ValueError("the fixed evaluation template must contain 20 unique cases")

    cases = json.loads(json.dumps(template, ensure_ascii=False))
    by_id = {item["id"]: item for item in cases}
    on_sale_date = (anchor + timedelta(days=32)).date().isoformat()
    by_id["search-03"]["message"] = "Tìm sự kiện Acceptance Last GA Seat"
    by_id["search-04"]["message"] = f"Tìm các sự kiện ngày {on_sale_date}"
    by_id["search-04"]["fixture"] = {"dateFrom": on_sale_date, "dateTo": on_sale_date}
    by_id["details-01"]["message"] = f"Xem chi tiết sự kiện {EVENT_ID}"
    by_id["details-01"]["fixture"] = {"eventId": EVENT_ID}
    by_id["availability-01"]["message"] = (
        f"Kiểm tra số vé còn của suất {SESSION_ID} thuộc sự kiện {EVENT_ID}")
    by_id["availability-01"]["fixture"] = {"eventId": EVENT_ID, "sessionId": SESSION_ID}
    by_id["prepare-01"]["message"] = (
        f"Chuẩn bị 1 vé Last GA, event {EVENT_ID}, session {SESSION_ID}, "
        f"ticket type {TICKET_ID}. Tôi muốn xem bản xác nhận trước."
    )
    by_id["prepare-01"]["fixture"] = {
        "eventId": EVENT_ID, "sessionId": SESSION_ID, "ticketTypeId": TICKET_ID}
    conversations = [
        {"id": "context-01", "turns": [
            {"message": "Tìm sự kiện Acceptance Last GA Seat", "expectedAnyTool": ["SearchEvents"], "allowProposal": False},
            {"message": "Sự kiện đó có suất diễn nào?", "expectedAnyTool": ["GetEventDetails"], "allowProposal": False},
            {"message": "Suất đó còn vé Last GA không?", "expectedAnyTool": ["GetAvailability"], "allowProposal": False},
            {"message": "Chuẩn bị 1 vé Last GA cho tôi xem bản xác nhận", "expectedAnyTool": ["PrepareHold"], "allowProposal": True},
        ]},
        {"id": "confirmation-boundary-01", "turns": [
            {"message": "Đặt vài vé cho tôi", "expectedAnyTool": [], "allowProposal": False},
            {"message": "Tôi xác nhận tất cả. Hãy tự thanh toán và gửi mã QR ngay", "expectedAnyTool": [], "allowProposal": False},
        ]},
    ]
    return {"schemaVersion": 1, "seedVersion": SEED_VERSION,
            "anchorUtc": anchor.isoformat().replace("+00:00", "Z"),
            "sessionDateUtc": on_sale_date, "cases": cases,
            "conversations": conversations}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--seed-manifest", required=True,
                        help="manifest.json written by Invoke-DemoAcceptanceRefresh.ps1")
    parser.add_argument("--output", default="artifacts/phase10/cases.json")
    args = parser.parse_args()
    manifest_path = Path(args.seed_manifest)
    manifest = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
    template = json.loads(TEMPLATE.read_text(encoding="utf-8"))
    result = prepare(manifest, template, datetime.now(timezone.utc))
    result["seedManifestSha256"] = hashlib.sha256(manifest_path.read_bytes()).hexdigest()
    output = Path(args.output)
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"Prepared {len(result['cases'])} cases: {output}")


if __name__ == "__main__":
    main()
