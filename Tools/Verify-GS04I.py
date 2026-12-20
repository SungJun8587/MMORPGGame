#!/usr/bin/env python3
"""GS04-I distribution integrity check. Offline; never contacts live services."""
import argparse
import hashlib
import json
from pathlib import Path
import sys
import zipfile

def digest(data):
    return hashlib.sha256(data).hexdigest()

def check_zip(path):
    with zipfile.ZipFile(path) as z:
        names = z.namelist()
        if len(names) != len(set(names)):
            raise ValueError("duplicate ZIP entries")
        if any(n.startswith("/") or ".." in Path(n).parts or "\\" in n for n in names):
            raise ValueError("unsafe archive path")
        bad = z.testzip()
        if bad:
            raise ValueError("ZIP CRC failed: " + bad)
        manifest = json.loads(z.read("Docs/GS04I_FileHashes.json"))
        expected = manifest["files"]
        actual = {n for n in names if not n.endswith("/") and n != "Docs/GS04I_FileHashes.json"}
        if set(expected) != actual:
            raise ValueError("manifest file list differs from archive: missing=%d unexpected=%d" %
                             (len(set(expected)-actual), len(actual-set(expected))))
        for name, hexdigest in expected.items():
            data = z.read(name)
            if digest(data) != hexdigest:
                raise ValueError("SHA-256 mismatch: " + name)
            if name.endswith(".cs") and not data.startswith(b"\xef\xbb\xbf"):
                raise ValueError("C# UTF-8 BOM missing: " + name)
        return {"status": "PASS", "files": len(actual), "cs": sum(n.endswith(".cs") for n in actual),
                "archive": str(path), "note": "integrity only; not runtime readiness"}

def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--archive", required=True)
    args = parser.parse_args()
    try:
        print(json.dumps(check_zip(Path(args.archive)), ensure_ascii=False, indent=2))
    except Exception as ex:
        print("FAIL: " + str(ex), file=sys.stderr)
        return 1
    return 0

if __name__ == "__main__":
    sys.exit(main())
