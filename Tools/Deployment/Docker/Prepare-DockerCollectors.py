"""Generate collector-only Docker config; never start containers or connect to DB."""
import argparse
import importlib.util
import json
from pathlib import Path
import sys


def prepare(config, output, scripts):
    config, output, scripts = (Path(p).resolve() for p in (config, output, scripts))
    if output.exists() or output.is_relative_to(config) or config.is_relative_to(output):
        raise ValueError('Output must be a new directory outside source config')
    sys.path.insert(0, str(scripts))
    spec = importlib.util.spec_from_file_location('docker_log_plan', scripts / 'Plan-LogServer.py')
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    # Validate using an absolute path in the host OS. Only the generated
    # collector JSON uses the Linux container mount path (/audit).
    entries = module.plan(config, str(output / 'audit'), False)
    if {e['scope'] for e in entries} != {'Global', 'Group01'}:
        raise ValueError('This compose pilot requires only Global and Group01 enabled')
    profile = json.loads((config / 'Environments/Docker.json').read_text(encoding='utf-8-sig'))
    if profile['MySqlEndpoint'] != {'Host': 'host.docker.internal', 'Port': 3306}:
        raise ValueError('Review compose pilot endpoint before proceeding')
    output.mkdir(parents=True, exist_ok=False)
    for e in entries:
        collector = e['collector'].copy()
        collector['Directory'] = '/audit'
        (output / f"LogServer.{e['scope']}.json").write_text(json.dumps(collector, indent=2, ensure_ascii=False)+'\n', encoding='utf-8')
    return output

if __name__ == '__main__':
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--config', required=True)
    p.add_argument('--output', required=True)
    p.add_argument('--scripts', required=True)
    a = p.parse_args()
    print('[PASS] collector config only:', prepare(a.config, a.output, a.scripts))
