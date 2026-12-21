"""Content-addressed cache for the reviewed client data exporter (Python 3.8+)."""
import argparse
import hashlib
import json
import pathlib
import shutil
import subprocess
import sys
import tempfile
import runpy

DATA = pathlib.Path(__file__).resolve().parents[1]
EXPORT = DATA / "Export"
MANIFEST = DATA / "Manifest"
SYNC = DATA / "Sync"


def digest(path):
    h = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def fingerprint(source):
    policy = json.loads((EXPORT / "ClientDataPolicy.json").read_text(encoding="utf-8-sig"))
    paths = [source / (name + ".json") for name in policy["tables"]]
    paths += [source / "Maps" / name for name in policy["maps"]]
    paths += [EXPORT / "ClientDataPolicy.json", MANIFEST / "manage_game_data_manifest.py", EXPORT / "Export-ClientData.py", pathlib.Path(__file__).resolve(), SYNC / "Sync-ClientData.py"]
    records = [(str(p), digest(p) if p.is_file() else None) for p in sorted(paths)]
    return hashlib.sha256(json.dumps(records).encode("utf-8")).hexdigest()


def inventory(root):
    return {p.relative_to(root).as_posix(): digest(p) for p in sorted(root.rglob("*")) if p.is_file()}


def valid(entry):
    try:
        expected = json.loads((entry / "inventory.json").read_text(encoding="utf-8"))
        return bool(expected) and expected == inventory(entry / "data")
    except (OSError, ValueError):
        return False


def prepare(source, cache):
    if sys.version_info < (3, 8):
        raise RuntimeError("Python 3.8+ required")
    if source == cache or source in cache.parents or cache in source.parents:
        raise ValueError("Source and cache must be separate")
    cache.mkdir(parents=True, exist_ok=True)
    key = fingerprint(source)
    entry = cache / key
    if valid(entry):
        print("ClientData cache HIT")
    else:
        # Never replace an entry potentially in use by another build.
        if entry.exists():
            entry = pathlib.Path(tempfile.mkdtemp(prefix=key + "-repair-", dir=cache))
            entry.rmdir()
        stage = pathlib.Path(tempfile.mkdtemp(prefix="stage-", dir=cache))
        try:
            subprocess.run([sys.executable, str(EXPORT / "Export-ClientData.py"), "--source", str(source), "--output", str(stage / "data")], check=True)
            if fingerprint(source) != key:
                raise RuntimeError("Client data changed during export; rebuild")
            (stage / "inventory.json").write_text(json.dumps(inventory(stage / "data")), encoding="utf-8")
            try:
                stage.rename(entry)
            except OSError:
                if not valid(entry):
                    raise
            print("ClientData cache MISS: exported")
        finally:
            if stage.exists():
                shutil.rmtree(stage)
    if fingerprint(source) != key:
        raise RuntimeError("Client data changed during build; rebuild")
    return entry / "data"


def main():
    parser = argparse.ArgumentParser()
    for name in ("source", "cache"):
        parser.add_argument("--" + name, required=True, type=pathlib.Path)
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--pointer", type=pathlib.Path)
    group.add_argument("--destination", type=pathlib.Path)
    args = parser.parse_args()
    stage = prepare(args.source.resolve(), args.cache.resolve())
    if args.pointer is not None:
        args.pointer.parent.mkdir(parents=True, exist_ok=True)
        args.pointer.write_text(str(stage) + "\n", encoding="utf-8")
    else:
        sync = runpy.run_path(str(SYNC / "Sync-ClientData.py"))["sync"]
        sync(stage, args.destination, args.cache / "sync-state")


if __name__ == "__main__":
    main()
