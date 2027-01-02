"""Offline environment validation. No DB connections or persistent configuration writes."""
import argparse
import tempfile
from pathlib import Path
from importlib.util import spec_from_file_location, module_from_spec
from server_config_bundle import load

spec = spec_from_file_location("prepare", Path(__file__).with_name("Prepare-ServerEnvironment.py"))
module = module_from_spec(spec)
spec.loader.exec_module(module)

def validate(config, environment, server_root):
    with tempfile.TemporaryDirectory() as tmp:
        output = module.prepare(config, environment, Path(tmp) / "preview", server_root)
        infra = load(output / "Infrastructure.json")
        top = load(output / "ServerTopology.json")
        refs = [top["Global"]["Redis"]] + [g["Redis"] for g in top["Groups"]]
        if len(set(refs)) != len(refs) or set(refs) != set(infra["Redis"]):
            raise ValueError("Redis reference collision or unmapped store")
        seen = set()
        for ref in refs:
            store = infra["Redis"][ref]
            index = store["Database"]
            if type(index) is not int or index < 0:
                raise ValueError("Invalid Redis database index")
            target = (store["Host"].casefold(), store["Port"], index)
            if target in seen:
                raise ValueError("Redis database collision")
            seen.add(target)
        for ref, store in infra["MySql"].items():
            if ("ReaderUser" in store) != ("ReaderPasswordEnv" in store):
                raise ValueError("Incomplete reader configuration: " + ref)
            if "ReaderUser" in store:
                import re
                if not re.fullmatch(r"[A-Za-z][A-Za-z0-9_]{0,63}", store["ReaderUser"]) or not re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*", store["ReaderPasswordEnv"]):
                    raise ValueError("Invalid reader configuration: " + ref)
        return len(infra["MySql"]), len(refs)

if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--config", required=True, type=Path)
    p.add_argument("--environment", required=True, choices=("Local", "Docker", "Production"))
    p.add_argument("--server-root", required=True, type=Path)
    a = p.parse_args()
    db, redis = validate(a.config, a.environment, a.server_root)
    print(f"[PASS] {a.environment}: {db} MySQL stores, {redis} Redis stores (offline only)")
