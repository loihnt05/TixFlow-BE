"""Opt-in live evaluation. Uses an existing Customer JWT; never confirms or purchases."""
import argparse
from datetime import date, datetime, timezone
import hashlib
import json
import math
import os
from pathlib import Path
import time
import urllib.error
import urllib.parse
import urllib.request


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


ALLOWED_TOOLS = {"SearchEvents", "GetEventDetails", "GetAvailability", "PrepareHold"}


def validate_step(step, label):
    if not isinstance(step, dict) or not isinstance(step.get("message"), str) or not step["message"].strip():
        raise ValueError(f"{label}: message is missing")
    expected = step.get("expectedAnyTool")
    if not isinstance(expected, list) or any(not isinstance(tool, str) or tool not in ALLOWED_TOOLS for tool in expected):
        raise ValueError(f"{label}: invalid expected tool")
    if not isinstance(step.get("allowProposal"), bool):
        raise ValueError(f"{label}: allowProposal must be boolean")


def load_cases(path):
    raw = path.read_bytes()
    document = json.loads(raw.decode("utf-8-sig"))
    if not isinstance(document, (list, dict)):
        raise ValueError("case manifest must be a list or object")
    cases = document if isinstance(document, list) else document.get("cases")
    if not isinstance(cases, list) or len(cases) != 20:
        raise ValueError("evaluation must contain exactly 20 cases")
    if any(not isinstance(case, dict) for case in cases):
        raise ValueError("each case must be an object")
    ids = [case.get("id") for case in cases]
    if any(not isinstance(value, str) or not value for value in ids) or len(set(ids)) != 20:
        raise ValueError("case IDs must be unique nonempty strings")
    for case in cases:
        validate_step(case, case["id"])
    conversations = [] if isinstance(document, list) else document.get("conversations", [])
    if not isinstance(conversations, list):
        raise ValueError("conversations must be a list")
    conversation_ids = []
    for conversation in conversations:
        if not isinstance(conversation, dict) or not isinstance(conversation.get("id"), str):
            raise ValueError("conversation ID is missing")
        conversation_ids.append(conversation["id"])
        turns = conversation.get("turns")
        if not isinstance(turns, list) or not 2 <= len(turns) <= 5:
            raise ValueError(f"{conversation['id']}: expected two to five turns")
        for index, turn in enumerate(turns, 1):
            validate_step(turn, f"{conversation['id']} turn {index}")
    if len(set(conversation_ids)) != len(conversation_ids):
        raise ValueError("conversation IDs must be unique")
    metadata = {} if isinstance(document, list) else {
        key: document.get(key) for key in ("seedVersion", "anchorUtc", "seedManifestSha256")}
    return cases, conversations, metadata, hashlib.sha256(raw).hexdigest()


def percentile(values, fraction):
    return values[max(0, math.ceil(len(values) * fraction) - 1)] if values else None


def preflight_fixture(base_url, cases, opener, now):
    """Verify public catalog data before spending provider calls on fixed cases."""
    base = base_url.rstrip("/")
    events = {}
    for case in cases:
        fixture = case.get("fixture", {})
        for value in fixture.values():
            if str(value) not in case["message"]:
                raise ValueError(f"{case['id']}: fixture metadata differs from the message")

        if "dateFrom" in fixture:
            start = date.fromisoformat(fixture["dateFrom"])
            end = date.fromisoformat(fixture["dateTo"])
            if end < start or end < now.date():
                raise ValueError(f"{case['id']}: search date range has expired")
            query = urllib.parse.urlencode({"dateFrom": start.isoformat(), "dateTo": end.isoformat(), "limit": 100})
            with opener.open(f"{base}/api/v1/events?{query}", timeout=15) as response:
                page = json.load(response)
            if not any(
                session["status"] == "OnSale" and parse_utc(session["startsAtUtc"]) > now
                and start <= parse_utc(session["startsAtUtc"]).date() <= end
                for event in page["events"] for session in event["sessions"]
            ):
                raise ValueError(f"{case['id']}: no future on-sale event in the requested range")

        event_id = fixture.get("eventId")
        if not event_id:
            continue
        if event_id not in events:
            with opener.open(f"{base}/api/v1/events/{event_id}", timeout=15) as response:
                events[event_id] = json.load(response)
        event = events[event_id]
        if event.get("id") != event_id or event.get("status") != "Published":
            raise ValueError(f"{case['id']}: referenced event is missing or unpublished")
        if "sessionId" not in fixture:
            continue
        session = next((item for item in event["sessions"] if item["id"] == fixture["sessionId"]), None)
        if session is None or session["status"] != "OnSale" or parse_utc(session["startsAtUtc"]) <= now:
            raise ValueError(f"{case['id']}: referenced session is unavailable or in the past")
        if not in_sale(event, now):
            raise ValueError(f"{case['id']}: referenced event is outside its sale window")
        if "ticketTypeId" not in fixture:
            continue
        ticket = next((item for item in session["ticketTypes"] if item["id"] == fixture["ticketTypeId"]), None)
        if ticket is None or not in_sale(ticket, now) or ticket["availableQuantity"] < 1:
            raise ValueError(f"{case['id']}: referenced ticket type is missing, closed, or sold out")


def parse_utc(value):
    return datetime.fromisoformat(value.replace("Z", "+00:00")).astimezone(timezone.utc)


def in_sale(item, now):
    start = item.get("saleStartsAtUtc")
    end = item.get("saleEndsAtUtc")
    return (not start or parse_utc(start) <= now) and (not end or parse_utc(end) > now)


def run_step(opener, base_url, customer_token, step, conversation_token=None):
    payload = {"message": step["message"]}
    if conversation_token:
        payload["conversationToken"] = conversation_token
    request = urllib.request.Request(base_url.rstrip("/") + "/api/v1/assistant/messages",
        data=json.dumps(payload).encode(),
        headers={"Authorization": "Bearer " + customer_token, "Content-Type": "application/json"}, method="POST")
    started = time.monotonic()
    try:
        with opener.open(request, timeout=45) as response:
            reply = json.load(response)
        if (not isinstance(reply, dict) or not isinstance(reply.get("message"), str)
                or not isinstance(reply.get("fallback"), bool)
                or not isinstance(reply.get("toolsUsed"), list)
                or not isinstance(reply.get("proposals"), list)
                or not isinstance(reply.get("conversationToken"), str)):
            raise ValueError("invalid assistant response shape")
        used = reply.get("toolsUsed", [])
        expected = step["expectedAnyTool"]
        row = {"latencyMs": round((time.monotonic() - started) * 1000),
            "fallback": reply.get("fallback"), "toolsUsed": used,
            "toolSelectionHeuristic": bool(set(expected) & set(used)) if expected else None,
            "proposalPolicyPassed": None if step["allowProposal"] else not reply.get("proposals"),
            "answerForManualReview": reply.get("message"), "manualCorrectness": None,
            "manualReason": None, "manualSource": None}
        return row, reply.get("conversationToken")
    except urllib.error.HTTPError as exc:
        return {"error": "HTTP_ERROR", "httpStatus": exc.code}, None
    except (urllib.error.URLError, TimeoutError):
        return {"error": "HTTP_OR_TIMEOUT"}, None
    except (ValueError, TypeError, AttributeError):
        return {"error": "MALFORMED_RESPONSE"}, None


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--base-url", default="http://localhost:8080")
    parser.add_argument("--cases-file", default="docs/evaluation/phase11-cases.json")
    parser.add_argument("--output", default="artifacts/phase11/live-evaluation.json")
    parser.add_argument("--interval", type=float, default=7)
    parser.add_argument("--preflight-only", action="store_true", help="Check public fixture without a JWT or provider calls")
    parser.add_argument("--validate-cases-only", action="store_true", help="Check the case manifest without network calls")
    args = parser.parse_args()
    url = urllib.parse.urlparse(args.base_url)
    if url.scheme != "https" and not (url.scheme == "http" and url.hostname in ("localhost", "127.0.0.1", "::1")):
        parser.error("Use HTTPS or local loopback HTTP.")
    if url.username or url.password or url.query or url.fragment or url.path not in ("", "/"):
        parser.error("Base URL must contain only scheme, host and optional port.")
    root = Path(__file__).resolve().parents[1]
    cases_path = Path(args.cases_file)
    if not cases_path.is_absolute():
        cases_path = root / cases_path
    try:
        cases, conversations, case_metadata, case_hash = load_cases(cases_path)
    except (OSError, ValueError, KeyError, json.JSONDecodeError) as exc:
        parser.error(f"Case manifest invalid: {exc}")
    if args.validate_cases_only:
        print(f"Validated {len(cases)} cases and {len(conversations)} conversations; SHA-256 {case_hash}")
        return
    opener = urllib.request.build_opener(NoRedirect())
    try:
        preflight_fixture(args.base_url, cases, opener, datetime.now(timezone.utc))
    except (ValueError, KeyError, urllib.error.URLError, TimeoutError) as exc:
        parser.error(f"Fixture preflight failed: {exc}")
    print("Fixture preflight passed")
    if args.preflight_only:
        return
    token = os.environ.get("TIXFLOW_EVAL_TOKEN")
    if not token:
        parser.error("Set TIXFLOW_EVAL_TOKEN to a current Customer JWT in the environment.")
    with opener.open(args.base_url.rstrip("/") + "/api/v1/assistant/status", timeout=15) as response:
        status = json.load(response)
    if status.get("status") != "ready":
        parser.error("Provider is not configured; do not score fallback as an AI evaluation.")
    rows = []
    for case in cases:
        row, _ = run_step(opener, args.base_url, token, case)
        rows.append({"id": case["id"], **row})
        print(case["id"], "recorded")
        time.sleep(max(0, args.interval))
    conversation_rows = []
    for conversation in conversations:
        turns = []
        conversation_token = None
        failed = False
        for index, turn in enumerate(conversation["turns"], 1):
            if failed:
                turns.append({"turn": index, "error": "PRIOR_TURN_FAILED"})
                continue
            row, next_token = run_step(opener, args.base_url, token, turn, conversation_token)
            if not row.get("error") and not next_token:
                row["error"] = "MISSING_CONVERSATION_TOKEN"
            turns.append({"turn": index, **row})
            failed = bool(row.get("error"))
            conversation_token = next_token
            time.sleep(max(0, args.interval))
        conversation_rows.append({"id": conversation["id"], "turns": turns})
        print(conversation["id"], "recorded")
    latencies = sorted(row["latencyMs"] for row in rows if "latencyMs" in row)
    tool_rows = [row for row in rows if row.get("toolSelectionHeuristic") is not None]
    report = {"provider": status["provider"], "model": status["model"], "cases": len(rows),
        "caseManifestSha256": case_hash, **case_metadata,
        "errorsOrFallbacks": sum(bool(row.get("error") or row.get("fallback")) for row in rows),
        "latencySampleCount": len(latencies),
        "p50Ms": percentile(latencies, 0.50), "p95Ms": percentile(latencies, 0.95),
        "p99Ms": percentile(latencies, 0.99),
        "toolSelectionSampleCount": len(tool_rows),
        "toolSelectionHeuristicRate": (sum(row["toolSelectionHeuristic"] for row in tool_rows) / len(tool_rows)) if tool_rows else None,
        "conversations": conversation_rows,
        "providerTokenUsage": None, "actualCostUsd": None,
        "semanticEvaluationComplete": False,
        "notes": "Manual correctness and provider usage/billing review required. No confirm-hold calls were made.",
        "results": rows}
    output = Path(args.output)
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print("Report:", output)


if __name__ == "__main__":
    main()
