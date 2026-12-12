"""Offline checks for backup integrity before an isolated restore drill."""
from datetime import datetime, timezone
import hashlib
import importlib.util
import io
from pathlib import Path
import tarfile
import tempfile
import unittest


SCRIPT = Path(__file__).resolve().parents[1] / "scripts/verify-backup.py"
spec = importlib.util.spec_from_file_location("verify_backup", SCRIPT)
verifier = importlib.util.module_from_spec(spec)
spec.loader.exec_module(verifier)


def add(archive, name, content=None, kind=None):
    item = tarfile.TarInfo(name)
    if content is None:
        item.type = tarfile.DIRTYPE if kind is None else kind
        item.mode = 0o700
        archive.addfile(item)
    else:
        item.size = len(content)
        archive.addfile(item, io.BytesIO(content))


def fixture(directory, extra=None, with_keys=True):
    root = Path(directory)
    (root / "tixflow.dump").write_bytes(b"PGDMP" + b"app fixture")
    (root / "keycloak.dump").write_bytes(b"PGDMP" + b"auth fixture")
    with tarfile.open(root / "keys.tar.gz", "w:gz") as archive:
        add(archive, "ticket-keys")
        add(archive, "assistant-keys")
        if with_keys:
            add(archive, "ticket-keys/v1.key", b"t" * 32)
            add(archive, "assistant-keys/key-123.xml", b"<key id='123'/>")
        if extra:
            extra(archive)
    lines = [f"{hashlib.sha256((root / name).read_bytes()).hexdigest()}  ./{name}"
             for name in sorted(verifier.FILES)]
    (root / "SHA256SUMS").write_text("\n".join(lines) + "\n", encoding="ascii")
    (root / "completed-at.txt").write_text(datetime.now(timezone.utc).isoformat() + "\n")


class BackupVerificationTests(unittest.TestCase):
    def test_valid_backup_reports_key_counts_without_key_material(self):
        with tempfile.TemporaryDirectory() as directory:
            fixture(directory)
            result = verifier.verify(directory, require_complete=True)
            self.assertTrue(result["verified"])
            self.assertEqual({"ticket-keys": 1, "assistant-keys": 1}, result["keyFileCounts"])
            self.assertNotIn("tttt", str(result))

    def test_changed_archive_fails_checksum_before_restore(self):
        with tempfile.TemporaryDirectory() as directory:
            fixture(directory)
            with (Path(directory) / "keys.tar.gz").open("ab") as output:
                output.write(b"changed")
            with self.assertRaisesRegex(ValueError, "checksum failed"):
                verifier.verify(directory, require_complete=True)

    def test_initial_backup_accepts_empty_persistent_key_directories(self):
        with tempfile.TemporaryDirectory() as directory:
            fixture(directory, with_keys=False)
            result = verifier.verify(directory, require_complete=True)
            self.assertEqual({"ticket-keys": 0, "assistant-keys": 0}, result["keyFileCounts"])

    def test_traversal_and_symlink_entries_are_rejected(self):
        for entry in (lambda archive: add(archive, "../escape", b"bad"),
                      lambda archive: add(archive, "ticket-keys/link", kind=tarfile.SYMTYPE),
                      lambda archive: add(archive, "ticket-keys//alias.key", b"a" * 32)):
            with self.subTest(entry=entry), tempfile.TemporaryDirectory() as directory:
                fixture(directory, entry)
                with self.assertRaisesRegex(ValueError, "unsafe or unexpected"):
                    verifier.verify(directory)

    def test_invalid_qr_key_is_rejected_even_with_matching_checksum(self):
        with tempfile.TemporaryDirectory() as directory:
            fixture(directory, lambda archive: add(archive, "ticket-keys/bad.key", b"short"))
            with self.assertRaisesRegex(ValueError, "invalid QR signing key"):
                verifier.verify(directory)


if __name__ == "__main__":
    unittest.main()
