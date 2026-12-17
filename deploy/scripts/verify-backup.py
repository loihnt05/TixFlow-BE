"""Read-only integrity and key-archive check for a TixFlow backup set."""
import argparse
from datetime import datetime, timedelta
import hashlib
import json
from pathlib import Path, PurePosixPath
import re
import tarfile
import xml.etree.ElementTree as ET


FILES = {"tixflow.dump", "keycloak.dump", "keys.tar.gz"}
MAX_KEY_FILE_BYTES = 1024 * 1024
MAX_ARCHIVE_BYTES = 64 * 1024 * 1024


def digest(path):
    value = hashlib.sha256()
    with path.open("rb") as source:
        for block in iter(lambda: source.read(1024 * 1024), b""):
            value.update(block)
    return value.hexdigest()


def verify(backup, require_complete=False):
    backup = Path(backup)
    if require_complete:
        stamp = (backup / "completed-at.txt").read_text(encoding="utf-8").strip()
        completed = datetime.fromisoformat(stamp.replace("Z", "+00:00"))
        if completed.utcoffset() != timedelta(0):
            raise ValueError("backup completion time must be UTC")
    entries = {}
    for line in (backup / "SHA256SUMS").read_text(encoding="ascii").splitlines():
        match = re.fullmatch(r"([0-9a-fA-F]{64})  \./([^/\\]+)", line)
        if not match or match[2] not in FILES or match[2] in entries:
            raise ValueError("invalid or duplicate backup checksum entry")
        entries[match[2]] = match[1].lower()
    if set(entries) != FILES:
        raise ValueError("backup checksums must cover both dumps and the key archive")
    sizes = {}
    for name, expected in entries.items():
        candidate = backup / name
        if not candidate.is_file() or candidate.is_symlink() or digest(candidate) != expected:
            raise ValueError(f"backup checksum failed: {name}")
        sizes[name] = candidate.stat().st_size
        if not sizes[name]:
            raise ValueError(f"backup file is empty: {name}")
    for name in ("tixflow.dump", "keycloak.dump"):
        with (backup / name).open("rb") as source:
            if source.read(5) != b"PGDMP":
                raise ValueError(f"not a PostgreSQL custom-format dump: {name}")

    seen = set()
    key_counts = {"ticket-keys": 0, "assistant-keys": 0}
    total_bytes = 0
    with tarfile.open(backup / "keys.tar.gz", mode="r:gz") as archive:
        for member in archive:
            name = member.name.removeprefix("./").rstrip("/")
            path = PurePosixPath(name)
            if (not name or name != path.as_posix() or path.is_absolute() or ".." in path.parts
                    or "\\" in name or name in seen or not 1 <= len(path.parts) <= 2
                    or path.parts[0] not in key_counts
                    or not (member.isdir() or member.isfile()) or len(seen) >= 10000):
                raise ValueError("unsafe or unexpected key archive entry")
            seen.add(name)
            if member.isdir():
                continue
            if len(path.parts) != 2 or member.size > MAX_KEY_FILE_BYTES:
                raise ValueError("invalid key archive file")
            total_bytes += member.size
            if total_bytes > MAX_ARCHIVE_BYTES:
                raise ValueError("key archive exceeds size limit")
            with archive.extractfile(member) as source:
                content = source.read(MAX_KEY_FILE_BYTES + 1)
            if len(content) != member.size:
                raise ValueError("key archive file is truncated")
            if path.parts[0] == "ticket-keys":
                if not re.fullmatch(r"[A-Za-z0-9-]{1,40}\.key", path.parts[1]) or len(content) != 32:
                    raise ValueError("invalid QR signing key entry")
            else:
                if not re.fullmatch(r"key-[A-Za-z0-9-]+\.xml", path.parts[1]):
                    raise ValueError("invalid Assistant Data Protection key entry")
                if ET.fromstring(content).tag != "key":
                    raise ValueError("invalid Assistant Data Protection key XML")
            key_counts[path.parts[0]] += 1
    if not {"ticket-keys", "assistant-keys"} <= seen:
        raise ValueError("key archive lacks a persistent key directory")
    return {"verified": True, "dumpBytes": {name: sizes[name] for name in ("tixflow.dump", "keycloak.dump")},
            "keyArchiveSha256": entries["keys.tar.gz"], "keyFileCounts": key_counts,
            "scope": "Checks backup bytes and archive safety; does not prove application restore or off-host copy"}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--backup", type=Path, required=True)
    parser.add_argument("--require-complete", action="store_true")
    args = parser.parse_args()
    print(json.dumps(verify(args.backup, args.require_complete), sort_keys=True))


if __name__ == "__main__":
    main()
