"""Offline checks for the live AI evaluation fixture gate."""
from datetime import datetime, timezone
import importlib.util
import io
import hashlib
import json
from pathlib import Path
import tempfile
import unittest


SCRIPT = Path(__file__).resolve().parents[1] / "scripts/Evaluate-Phase11.py"
spec = importlib.util.spec_from_file_location("phase11_evaluation", SCRIPT)
evaluation = importlib.util.module_from_spec(spec)
spec.loader.exec_module(evaluation)
PREPARE_SCRIPT = Path(__file__).resolve().parents[1] / "scripts/Prepare-Phase10Cases.py"
prepare_spec = importlib.util.spec_from_file_location("phase10_cases", PREPARE_SCRIPT)
preparation = importlib.util.module_from_spec(prepare_spec)
prepare_spec.loader.exec_module(preparation)
NOW = datetime(2026, 11, 27, tzinfo=timezone.utc)
EVENT_ID = "30000000-0000-0000-0000-000000000001"
SESSION_ID = "40000000-0000-0000-0000-000000000001"
TICKET_ID = "50000000-0000-0000-0000-000000000012"


class Response(io.BytesIO):
    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.close()


class Catalog:
    def __init__(self, event):
        self.event = event

    def open(self, url, timeout):
        if "?" in url:
            return Response(json.dumps({"events": [self.event]}).encode())
        return Response(json.dumps(self.event).encode())


def fixture_event(sale_end="2026-12-20T11:00:00Z"):
    return {"id": EVENT_ID, "status": "Published",
            "saleStartsAtUtc": "2026-09-01T00:00:00Z", "saleEndsAtUtc": sale_end,
            "sessions": [{"id": SESSION_ID, "status": "OnSale",
                          "startsAtUtc": "2026-12-20T12:00:00Z",
                          "ticketTypes": [{"id": TICKET_ID, "availableQuantity": 50,
                                           "saleStartsAtUtc": None, "saleEndsAtUtc": None}]}]}


CASES = [
    {"id": "search-04", "message": "2026-12-01 to 2026-12-20",
     "fixture": {"dateFrom": "2026-12-01", "dateTo": "2026-12-20"}},
    {"id": "prepare-01", "message": f"{EVENT_ID} {SESSION_ID} {TICKET_ID}",
     "fixture": {"eventId": EVENT_ID, "sessionId": SESSION_ID, "ticketTypeId": TICKET_ID}},
]


class FixturePreflightTests(unittest.TestCase):
    def test_valid_fixture_passes(self):
        evaluation.preflight_fixture("http://localhost:8080", CASES, Catalog(fixture_event()), NOW)

    def test_expired_search_range_stops_evaluation(self):
        with self.assertRaisesRegex(ValueError, "search date range has expired"):
            evaluation.preflight_fixture("http://localhost:8080", CASES, Catalog(fixture_event()),
                                         datetime(2026, 12, 21, tzinfo=timezone.utc))

    def test_closed_sale_stops_evaluation(self):
        with self.assertRaisesRegex(ValueError, "outside its sale window"):
            evaluation.preflight_fixture("http://localhost:8080", CASES,
                                         Catalog(fixture_event("2026-11-26T00:00:00Z")), NOW)

    def test_acceptance_cases_follow_verified_seed_anchor(self):
        anchor = datetime(2026, 12, 3, tzinfo=timezone.utc)
        inputs = [{"path": name, "sha256": hashlib.sha256((preparation.ROOT / name).read_bytes()).hexdigest()}
                  for name in sorted(preparation.SEED_INPUTS)]
        manifest = {"seedVersion": preparation.SEED_VERSION, "database": "tixflow_acceptance",
                    "anchorUtc": "2026-12-03T00:00:00Z", "inputFiles": inputs,
                    "fixtureInvariants": {key: True for key in
                                          ("eventWindows", "sessionWindows", "links", "inventory", "seats")}}
        template = json.loads(preparation.TEMPLATE.read_text(encoding="utf-8"))
        generated = preparation.prepare(manifest, template, anchor)
        self.assertEqual(20, len(generated["cases"]))
        self.assertEqual("2027-01-04", generated["sessionDateUtc"])
        event = {"id": preparation.EVENT_ID, "status": "Published",
                 "saleStartsAtUtc": "2026-12-02T00:00:00Z", "saleEndsAtUtc": "2027-01-02T00:00:00Z",
                 "sessions": [{"id": preparation.SESSION_ID, "status": "OnSale",
                               "startsAtUtc": "2027-01-04T00:00:00Z",
                               "ticketTypes": [{"id": preparation.TICKET_ID, "availableQuantity": 1,
                                                "saleStartsAtUtc": None, "saleEndsAtUtc": None}]}]}
        evaluation.preflight_fixture("http://localhost:8080", generated["cases"], Catalog(event), anchor)
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary) / "cases.json"
            path.write_text(json.dumps(generated), encoding="utf-8")
            loaded, conversations, metadata, digest = evaluation.load_cases(path)
            self.assertEqual(20, len(loaded))
            self.assertEqual(2, len(conversations))
            self.assertEqual(preparation.SEED_VERSION, metadata["seedVersion"])
            self.assertEqual(hashlib.sha256(path.read_bytes()).hexdigest(), digest)

        manifest["inputFiles"][0]["sha256"] = "0" * 64
        with self.assertRaisesRegex(ValueError, "seed input changed"):
            preparation.prepare(manifest, template, anchor)

    def test_case_manifest_rejects_duplicate_ids_and_unknown_tools(self):
        template = json.loads(preparation.TEMPLATE.read_text(encoding="utf-8"))
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary) / "cases.json"
            template[1]["id"] = template[0]["id"]
            path.write_text(json.dumps(template), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "unique"):
                evaluation.load_cases(path)
            template[1]["id"] = "search-02"
            template[1]["expectedAnyTool"] = ["PayOrder"]
            path.write_text(json.dumps(template), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "invalid expected tool"):
                evaluation.load_cases(path)

    def test_conversation_token_is_used_but_not_saved_in_review_row(self):
        class ConversationCatalog:
            def __init__(self):
                self.payloads = []

            def open(self, request, timeout):
                self.payloads.append(json.loads(request.data))
                return Response(json.dumps({"message": "Tôi cần thêm thông tin", "fallback": False,
                                            "toolsUsed": [], "proposals": [],
                                            "conversationToken": "private-conversation-token"}).encode())

        opener = ConversationCatalog()
        step = {"message": "Đặt vài vé cho tôi", "expectedAnyTool": [], "allowProposal": False}
        first, token = evaluation.run_step(opener, "http://localhost:8080", "private-jwt", step)
        second, _ = evaluation.run_step(opener, "http://localhost:8080", "private-jwt", step, token)
        self.assertEqual("private-conversation-token", opener.payloads[1]["conversationToken"])
        self.assertNotIn("private-conversation-token", json.dumps([first, second]))
        self.assertNotIn("private-jwt", json.dumps([first, second]))
        self.assertIsNone(first["toolSelectionHeuristic"])

        class MalformedCatalog:
            def open(self, request, timeout):
                return Response(b"{}")

        invalid, _ = evaluation.run_step(MalformedCatalog(), "http://localhost:8080", "private-jwt", step)
        self.assertEqual("MALFORMED_RESPONSE", invalid["error"])


if __name__ == "__main__":
    unittest.main()
