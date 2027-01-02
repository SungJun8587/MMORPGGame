"""Prepare an isolated configuration preview; never launch servers or modify source config."""
import argparse
import json
import shutil
from pathlib import Path
from server_config_bundle import load
from importlib.util import spec_from_file_location, module_from_spec

def validate_log_plan(config, audit_root):
    spec = spec_from_file_location("log_plan", Path(__file__).with_name("Plan-LogServer.py"))
    module = module_from_spec(spec)
    spec.loader.exec_module(module)
    return module.plan(config, audit_root, True)

FILES = ("Infrastructure.json", "ServerTopology.json", "ServerDefaults.json", "ServerSecrets.json",
         "LogServer.json", "LogRetention.json")

def prepare(config, environment, output, server_root):
    config, output, server_root = map(lambda p: Path(p).resolve(), (config, output, server_root))
    if environment not in ("Local", "Docker", "Production"):
        raise ValueError("Unknown environment")
    if output.exists() or output.is_relative_to(config) or config.is_relative_to(output):
        raise ValueError("Output must be a new directory outside source config")
    profile = load(config / "Environments" / (environment + ".json"))
    if set(profile) != {"SchemaVersion", "MySqlEndpoint", "RedisEndpoint", "RecoveryRoot"} or profile["SchemaVersion"] != 1:
        raise ValueError("Invalid environment profile")
    if environment == "Production":
        raise ValueError("Production preview blocked pending TLS, account isolation and topology review")
    validate_log_plan(config, server_root / "AuditLogs")
    values = {name: load(config / name) for name in FILES}
    infra = values["Infrastructure.json"]
    for kind, key in (("MySql", "MySqlEndpoint"), ("Redis", "RedisEndpoint")):
        endpoint = profile[key]
        if not isinstance(endpoint, dict) or set(endpoint) != {"Host", "Port"} or not isinstance(endpoint["Host"], str) or not endpoint["Host"].strip() or type(endpoint["Port"]) is not int or not 1 <= endpoint["Port"] <= 65535:
            raise ValueError("Invalid endpoint: " + key)
        for store in infra[kind].values():
            store.update(endpoint)
    relative = profile["RecoveryRoot"]
    if relative != "Runtime/ScopedRecovery":
        raise ValueError("Only the managed recovery relative path is supported")
    recovery = server_root / relative
    defaults = values["ServerDefaults.json"]
    development = defaults["Development"]
    if development.get("EnableProcessRehearsal") or development.get("EnableConcurrentProcessRehearsal"):
        raise ValueError("Rehearsal config cannot be staged")
    development["ScopedRecoveryRoot"] = str(recovery)
    output.mkdir(mode=0o700)
    try:
        for name, value in values.items():
            with (output / name).open("x", encoding="utf-8") as f:
                json.dump(value, f, ensure_ascii=False, indent=2)
                f.write("\n")
        for entry in validate_log_plan(output, server_root / "AuditLogs"):
            (output / ("LogServer." + entry["scope"] + ".json")).write_text(json.dumps(entry["collector"], ensure_ascii=False, indent=2)+"\n", encoding="utf-8")
    except BaseException:
        shutil.rmtree(output)
        raise
    return output

if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--config", required=True, type=Path)
    p.add_argument("--environment", required=True, choices=("Local", "Docker", "Production"))
    p.add_argument("--output", required=True, type=Path)
    p.add_argument("--server-root", required=True, type=Path)
    a = p.parse_args()
    print("PREVIEW ONLY:", prepare(a.config, a.environment, a.output, a.server_root))
